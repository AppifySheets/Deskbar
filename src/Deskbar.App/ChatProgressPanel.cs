using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// WHAT CLAUDE IS DOING NOW, ABOVE THE COMMENT BOX (task e89c5fa8, option A of the mockup the owner picked: "i want to see
// progress in the chat as soon as claude starts working on it, similar to how it did in the vscode and terminal windows").
// The terminal keeps two things in view at its foot while Claude works, and this keeps the same two at the page's foot,
// docked above the comment box (TasksWindow.DockedBox.cs) so they stay in view however far up the chat is scrolled:
//   * CLAUDE'S TO-DO LIST, when it has made one (TodoWrite, or TaskCreate and TaskUpdate; ChatProgress.Plan): "Claude's
//     plan · 2 of 4 done" and one line per item, marked [x] done, [~] under way, [ ] not started. Shapes and words, never
//     colour alone (the owner is colourblind; the Inbox's rule, InboxMarks).
//   * THE WORKING LINE: a turning arc, "Working", what is happening ("running dotnet test · 18 s", or "thinking" between
//     steps), and the turn's clock and tokens ("turn 1 m 12 s · ↓ 3.1k tokens").
//   * WHAT RUNS IN THE BACKGROUND (task de58043b, option 1 of its mockup: "when task has subagents running, i want to see
//     it in the progress as well"): "Running in the background · 2", then one row per subagent, command or Monitor that
//     Claude started and that has not reported back (ChatProgress.Background). A subagent's row says its model, how long
//     it has run and its step count, and under it the step it is on ("running dotnet test · 1 m 04 s"), read from its own
//     transcript. This card outlives the turn: Claude often ends its turn saying it waits for the tests while a subagent
//     runs them, and the page then still shows that something works.
// All of it shows only for a LIVE session: the transcript cannot tell a killed process from a busy one, the session's
// state can. The plan and the working line need a turn under way (ChatProgress.Working); the background card does not.
//
// The transcript poll (InboxTranscript) brings new progress only when the file grows, every two seconds at most, so the
// clock would stand still between steps; a one-second timer runs while the line shows and only rewrites its words. It is
// stopped whenever the line hides or leaves the window, so a page with no turn costs nothing.
internal sealed class ChatProgressPanel : StackPanel
{
    /// <summary>The Tag of the panel, for the tests.</summary>
    internal const string PanelTag = "chat-progress";

    /// <summary>The Tag of the working line, for the tests.</summary>
    internal const string WorkingTag = "chat-working";

    /// <summary>The Tag of the to-do card, for the tests.</summary>
    internal const string PlanTag = "chat-plan";

    /// <summary>How many items of a long to-do list are listed; the rest are counted.</summary>
    internal const int PlanShown = 8;

    /// <summary>The Tag of the background card, for the tests.</summary>
    internal const string BackgroundTag = "chat-background";

    /// <summary>How many background jobs get a row; the rest are counted.</summary>
    internal const int BackgroundShown = 6;

    readonly Func<DateTimeOffset> now;
    readonly Border plan = new() { Tag = PlanTag };
    readonly StackPanel planRows = new();
    readonly TextBlock planTitle = new() { FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = InboxLook.Ink3, Margin = new Thickness(0, 0, 0, 3) };
    // A wrap panel: on a narrow page the clock goes to a second line rather than being cut off.
    readonly WrapPanel working = new() { Tag = WorkingTag, Orientation = Orientation.Horizontal };
    readonly TextBlock doing = new() { FontSize = 12.5, Foreground = InboxLook.Ink2, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock clock = new() { FontSize = 12.5, Foreground = InboxLook.Ink3, VerticalAlignment = VerticalAlignment.Center };
    readonly Border jobs = new() { Tag = BackgroundTag };
    readonly StackPanel jobRows = new();
    readonly TextBlock jobsTitle = new() { FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = InboxLook.Ink3, Margin = new Thickness(0, 0, 0, 3) };
    readonly DispatcherTimer tick;
    // Waking: what Deskbar is doing to the session while it cannot run yet (Deskbar task 05ff383d), said in place of a turn.
    // Live: whether the session runs, without which neither the turn nor the background card is believed (see the header).
    (ChatProgress Progress, ChatStep? Running, ClaudeWakeStep? Waking, bool Live) shown = (ChatProgress.None, null, null, false);

    // A turn under way in a live session: what the working line says when there is one, ahead of any wake step.
    bool Turn => shown.Live && shown.Progress.Working;

    public ChatProgressPanel(Func<DateTimeOffset> now)
    {
        this.now = now;
        Tag = PanelTag;
        Visibility = Visibility.Collapsed;

        // The card: a raised surface like the Inbox's cards, the title and the rows.
        var card = new StackPanel();
        card.Children.Add(planTitle);
        card.Children.Add(planRows);
        plan.Child = card;
        plan.Background = InboxLook.Surface;
        plan.BorderBrush = InboxLook.Hairline;
        plan.BorderThickness = new Thickness(1);
        plan.CornerRadius = new CornerRadius(10);
        plan.Padding = new Thickness(11, 8, 11, 8);
        plan.Margin = new Thickness(10, 6, 10, 0);

        // The background card: the same surface, its title and a row per job (Jobs).
        var jobsCard = new StackPanel();
        jobsCard.Children.Add(jobsTitle);
        jobsCard.Children.Add(jobRows);
        jobs.Child = jobsCard;
        jobs.Background = InboxLook.Surface;
        jobs.BorderBrush = InboxLook.Hairline;
        jobs.BorderThickness = new Thickness(1);
        jobs.CornerRadius = new CornerRadius(10);
        jobs.Padding = new Thickness(11, 8, 11, 8);
        jobs.Margin = new Thickness(10, 6, 10, 0);
        AutomationProperties.SetName(jobs, "Running in the background");

        // The line: arc, "Working", what now, the clock.
        var arc = InboxMarks.Icon("working", 14, InboxLook.Blue, turning: true);
        arc.VerticalAlignment = VerticalAlignment.Center;
        arc.Margin = new Thickness(0, 0, 8, 0);
        working.Children.Add(arc);
        working.Children.Add(new TextBlock
        {
            Text = "Working", FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = InboxLook.Ink, VerticalAlignment = VerticalAlignment.Center,
        });
        working.Children.Add(doing);
        working.Children.Add(clock);
        working.Margin = new Thickness(14, 6, 10, 2);
        AutomationProperties.SetName(working, "Claude is working");

        Children.Add(plan);
        Children.Add(jobs);
        Children.Add(working);

        tick = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        tick.Tick += (_, _) => Words();
        // Only a line on screen ticks.
        IsVisibleChanged += (_, _) => Clock();
        Unloaded += (_, _) => tick.Stop();
        Loaded += (_, _) => Clock();
    }

    /// <summary>For the tests: the working line's words, and the card's title ("" when it does not show).</summary>
    internal string WorkingWords => Visibility == Visibility.Visible ? doing.Text + clock.Text : "";

    internal string PlanWords => Visibility == Visibility.Visible && plan.Visibility == Visibility.Visible ? planTitle.Text : "";

    /// <summary>For the tests: the background card's title and each row's words, one line each ("" when it does not show).</summary>
    internal string BackgroundWords => Visibility == Visibility.Visible && jobs.Visibility == Visibility.Visible
        ? string.Join("\n", new[] { jobsTitle.Text }.Concat(jobRows.Children.OfType<FrameworkElement>().Select(AutomationProperties.GetName)))
        : "";

    /// <summary>For the tests: whether the working line shows.</summary>
    internal bool WorkingShown => Visibility == Visibility.Visible && working.Visibility == Visibility.Visible;

    /// <summary>
    /// Takes the poll's latest: the progress, the items (whose newest unfinished step is what "running" names) and whether
    /// the session is live. Shows nothing for a session that is not live, or that is neither in a turn nor running anything in
    /// the background, unless Deskbar is compacting or waking it (`waking`, Deskbar task 05ff383d): then the working line
    /// says that, so the minute or two before a cold session runs again does not look like nothing at work.
    /// </summary>
    public void Show(ChatProgress? progress, IReadOnlyList<ChatItem> items, bool live, ClaudeWakeStep? waking = null)
    {
        var p = progress ?? ChatProgress.None;
        // WHILE DESKBAR WAKES THE SESSION (Deskbar task 05ff383d): the compaction before a resume and the resume itself, both
        // while the session is not live. Once it runs, its transcript decides, turn or no turn: the wake step's own end is
        // only seen at the next session list (up to a poll later), and a message's resume keeps counting as taken for two
        // polls after it went (ClaudeSessions.MessageTail), so a live session's idle page would say "waking" under a reply
        // already written (review of the branch).
        // A hosted session's step (ClaudeWakeStep.Server, Deskbar task ec5f971a) is the exception: the server says it works
        // before this PC's copy of the transcript shows the turn, so it shows live too, and the transcript's own words take
        // over once its turn is there (Words, by Turn).
        var wake = live && waking is not { Server.HasValue: true } ? null : waking;
        var on = live && (p.Working || Running(p.Background, now()).Any()) || wake is not null;
        Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (!on)
        {
            tick.Stop();
            return;
        }
        working.Visibility = live && p.Working || wake is not null ? Visibility.Visible : Visibility.Collapsed;
        // The step under way: the newest run's last step with no result, Deskbar's own housekeeping left out as the chat
        // leaves it out (ClaudeChatStream).
        var running = items.LastOrDefault() is ChatSteps run && run.Steps.LastOrDefault(s => !s.Housekeeping) is { Done: false, Stopped: false } step ? step : null;
        shown = (p, running, wake, live);
        // The plan is the turn's: once the turn is over, the card left is the background one. A wake step has no plan.
        Plan(Turn ? p.Plan : []);
        Words();
        Clock();
    }

    void Clock()
    {
        if (IsVisible && Visibility == Visibility.Visible) tick.Start();
        else tick.Stop();
    }

    void Words()
    {
        var (p, running, waking, live) = shown;
        var at = now();
        // A wake step (Deskbar task 05ff383d) says what Deskbar does and for how long, and nothing of the transcript's last
        // turn, which is over: "Working · compacting the conversation before resuming · 42 s".
        if (!Turn && waking is { } wake)
        {
            doing.Text = " · " + wake.Words + (wake.Since.HasValue ? " · " + ChatStepResults.Duration(Positive(at - wake.Since.Value)) : "");
            clock.Text = "";
            AutomationProperties.SetHelpText(working, doing.Text.TrimStart(' ', '·'));
            Jobs(live ? p.Background : [], at);
            return;
        }
        doing.Text = running is { } step
            ? " · running " + ChatStepIcons.TextOf(step) + (step.At.HasValue ? " · " + ChatStepResults.Duration(Positive(at - step.At.Value)) : "")
            : " · thinking";
        var parts = new List<string>();
        if (p.Since.HasValue) parts.Add("turn " + ChatStepResults.Duration(Positive(at - p.Since.Value)));
        if (p.OutputTokens > 0) parts.Add("↓ " + Tokens(p.OutputTokens) + " tokens");
        clock.Text = parts.Count > 0 ? " · " + string.Join(" · ", parts) : "";
        AutomationProperties.SetHelpText(working, doing.Text.TrimStart(' ', '·') + clock.Text);
        Jobs(p.Background, at);
    }

    // The jobs still running at `at`: a Monitor past its timeout has ended even if its report has not been read yet.
    static IEnumerable<BackgroundJob> Running(IReadOnlyList<BackgroundJob> all, DateTimeOffset at) =>
        all.Where(j => !(j.Until.HasValue && j.Until.Value <= at));

    // The rows on screen, one per job shown, and the key of the list they were built for (each job's id and kind, and how
    // many were left out). A row's turning arc starts its turn when it is loaded, so the rows are built again only when the
    // key changes; every other tick only rewrites their words, or each arc would snap back to its start every second.
    readonly List<(StackPanel Row, TextBlock Name, TextBlock Meta, TextBlock Doing)> jobViews = [];
    string jobKey = "";

    // The background card: the title, a row per job, and a count of what is left out. Shapes and words, never colour alone:
    // the turning arc and the words say "running".
    void Jobs(IReadOnlyList<BackgroundJob> all, DateTimeOffset at)
    {
        var list = Running(all, at).ToList();
        jobs.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        // The last Monitor timed out between two polls and no turn is under way: nothing is left to show.
        if (list.Count == 0 && !Turn && shown.Waking is null)
        {
            Visibility = Visibility.Collapsed;
            tick.Stop();
        }
        var shownJobs = list.Take(BackgroundShown).ToList();
        var more = list.Count - shownJobs.Count;
        var key = string.Join("|", shownJobs.Select(j => j.Kind + ":" + j.Id)) + "+" + more;
        if (key != jobKey)
        {
            jobKey = key;
            jobRows.Children.Clear();
            jobViews.Clear();
            foreach (var view in shownJobs.Select(_ => JobRow()))
            {
                jobViews.Add(view);
                jobRows.Children.Add(view.Row);
            }
            if (more > 0) jobRows.Children.Add(Counted(more == 1 ? "1 more" : $"{more} more"));
        }
        if (list.Count == 0) return;
        jobsTitle.Text = $"Running in the background · {list.Count}";
        foreach (var (job, view) in shownJobs.Zip(jobViews)) Fill(view, job, at);
    }

    // One job's row: arc, name and meta on the first line, what a subagent does now on the second.
    static (StackPanel Row, TextBlock Name, TextBlock Meta, TextBlock Doing) JobRow()
    {
        var first = new WrapPanel { Orientation = Orientation.Horizontal };
        var arc = InboxMarks.Icon("working", 12, InboxLook.Blue, turning: true);
        arc.VerticalAlignment = VerticalAlignment.Center;
        arc.Margin = new Thickness(0, 0, 8, 0);
        first.Children.Add(arc);
        var name = new TextBlock
        {
            FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = InboxLook.Ink,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0),
        };
        var meta = new TextBlock { FontSize = 12.5, Foreground = InboxLook.Ink3, VerticalAlignment = VerticalAlignment.Center };
        first.Children.Add(name);
        first.Children.Add(meta);
        var doing = new TextBlock
        {
            FontSize = 12.5, Foreground = InboxLook.Ink2, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(20, 0, 0, 0),
        };
        var row = new StackPanel { Margin = new Thickness(0, 2, 0, 2) };
        row.Children.Add(first);
        row.Children.Add(doing);
        return (row, name, meta, doing);
    }

    // A row's words: the name, then "Sonnet · 6 m 12 s · 23 steps" (a subagent), "command · 2 m 30 s", "workflow · 4 m" or
    // "monitor · 2 m"; and, for a subagent, what it does now ("running Ran dotnet test · 1 m 4 s", "thinking" between steps, "starting" before its first).
    static void Fill((StackPanel Row, TextBlock Name, TextBlock Meta, TextBlock Doing) view, BackgroundJob job, DateTimeOffset at)
    {
        var ran = job.Since.HasValue ? ChatStepResults.Duration(Positive(at - job.Since.Value)) : "";
        var meta = job.Kind switch
        {
            BackgroundKind.Agent => new[] { job.Model.Length > 0 ? job.Model : "subagent", ran, job.Steps == 1 ? "1 step" : job.Steps > 1 ? $"{job.Steps} steps" : "" },
            BackgroundKind.Command => ["command", ran],
            BackgroundKind.Workflow => ["workflow", ran],
            _ => ["monitor", ran],
        };
        var metaText = string.Join(" · ", meta.Where(m => m.Length > 0));
        var doingNow = job.Kind != BackgroundKind.Agent ? ""
            : job.Doing is { } step ? "running " + ChatStepIcons.TextOf(step) + (step.At.HasValue ? " · " + ChatStepResults.Duration(Positive(at - step.At.Value)) : "")
            : job.Steps > 0 ? "thinking" : "starting";
        view.Name.Text = job.Label;
        view.Meta.Text = metaText;
        view.Doing.Text = doingNow;
        view.Doing.Visibility = doingNow.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(view.Row, job.Label + " · " + metaText + (doingNow.Length > 0 ? " · " + doingNow : ""));
    }

    // A clock behind the transcript's own (the file's times are the API's, this PC's may differ by a second) reads 1 s.
    static TimeSpan Positive(TimeSpan span) => span < TimeSpan.Zero ? TimeSpan.Zero : span;

    // "840", "3.1k", "12k": the terminal's way of writing a token count.
    internal static string Tokens(long count) =>
        count < 1000 ? count.ToString(System.Globalization.CultureInfo.InvariantCulture)
        : count < 10_000 ? (count / 1000.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "k"
        : (count / 1000).ToString(System.Globalization.CultureInfo.InvariantCulture) + "k";

    // The to-do card: hidden with no list; a long list shows PlanShown items from just before the first unfinished one, so
    // what Claude is on is always in view, and counts what it leaves out above and below.
    void Plan(IReadOnlyList<PlanItem> items)
    {
        plan.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        planRows.Children.Clear();
        if (items.Count == 0) return;
        var done = items.Count(i => i.State == PlanState.Done);
        planTitle.Text = $"Claude's plan · {done} of {items.Count} done";
        var firstOpen = items.Select((item, index) => (Item: item, Index: index)).FirstOrDefault(x => x.Item.State != PlanState.Done, (Item: items[^1], Index: items.Count - 1)).Index;
        var start = items.Count <= PlanShown ? 0 : Math.Clamp(firstOpen - 1, 0, items.Count - PlanShown);
        if (start > 0) planRows.Children.Add(Counted(start == 1 ? "1 more above" : $"{start} more above"));
        foreach (var item in items.Skip(start).Take(PlanShown)) planRows.Children.Add(Row(item));
        var below = items.Count - start - PlanShown;
        if (below > 0) planRows.Children.Add(Counted(below == 1 ? "1 more" : $"{below} more"));
    }

    static UIElement Row(PlanItem item)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 1) };
        line.Children.Add(new TextBlock
        {
            Text = item.State switch { PlanState.Done => "[x]", PlanState.Active => "[~]", _ => "[ ]" },
            FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, Foreground = InboxLook.Ink2,
            Width = 26, VerticalAlignment = VerticalAlignment.Center,
        });
        line.Children.Add(new TextBlock
        {
            Text = item.Text, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
            Foreground = item.State switch { PlanState.Done => InboxLook.Ink3, PlanState.Active => InboxLook.Ink, _ => InboxLook.Ink2 },
            FontWeight = item.State == PlanState.Active ? FontWeights.SemiBold : FontWeights.Normal,
        });
        AutomationProperties.SetName(line, item.Text + item.State switch { PlanState.Done => ", done", PlanState.Active => ", under way", _ => ", not started" });
        return line;
    }

    static TextBlock Counted(string words) => new() { Text = words, FontSize = 11.5, Foreground = InboxLook.Ink3, Margin = new Thickness(26, 1, 0, 1) };
}
