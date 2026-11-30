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
// Both show only while a LIVE session is in a turn (ChatProgress.Working): the transcript cannot tell a killed process
// from a busy one, the session's state can.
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

    readonly Func<DateTimeOffset> now;
    readonly Border plan = new() { Tag = PlanTag };
    readonly StackPanel planRows = new();
    readonly TextBlock planTitle = new() { FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = InboxLook.Ink3, Margin = new Thickness(0, 0, 0, 3) };
    // A wrap panel: on a narrow page the clock goes to a second line rather than being cut off.
    readonly WrapPanel working = new() { Tag = WorkingTag, Orientation = Orientation.Horizontal };
    readonly TextBlock doing = new() { FontSize = 12.5, Foreground = InboxLook.Ink2, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock clock = new() { FontSize = 12.5, Foreground = InboxLook.Ink3, VerticalAlignment = VerticalAlignment.Center };
    readonly DispatcherTimer tick;
    (ChatProgress Progress, ChatStep? Running) shown = (ChatProgress.None, null);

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

    /// <summary>
    /// Takes the poll's latest: the progress, the items (whose newest unfinished step is what "running" names) and whether
    /// the session is live. Shows nothing for a session that is not live or not in a turn.
    /// </summary>
    public void Show(ChatProgress? progress, IReadOnlyList<ChatItem> items, bool live)
    {
        var p = progress ?? ChatProgress.None;
        var on = live && p.Working;
        Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (!on)
        {
            tick.Stop();
            return;
        }
        // The step under way: the newest run's last step with no result, Deskbar's own housekeeping left out as the chat
        // leaves it out (ClaudeChatStream).
        var running = items.LastOrDefault() is ChatSteps run && run.Steps.LastOrDefault(s => !s.Housekeeping) is { Done: false } step ? step : null;
        shown = (p, running);
        Plan(p.Plan);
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
        var (p, running) = shown;
        var at = now();
        doing.Text = running is { } step
            ? " · running " + ChatStepIcons.TextOf(step) + (step.At.HasValue ? " · " + ChatStepResults.Duration(Positive(at - step.At.Value)) : "")
            : " · thinking";
        var parts = new List<string>();
        if (p.Since.HasValue) parts.Add("turn " + ChatStepResults.Duration(Positive(at - p.Since.Value)));
        if (p.OutputTokens > 0) parts.Add("↓ " + Tokens(p.OutputTokens) + " tokens");
        clock.Text = parts.Count > 0 ? " · " + string.Join(" · ", parts) : "";
        AutomationProperties.SetHelpText(working, doing.Text.TrimStart(' ', '·') + clock.Text);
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
