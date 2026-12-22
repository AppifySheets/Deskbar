using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE PAGE'S TERMINAL TAB (task e89c5fa8, option B, which the owner picked together with A: "B and all of A in chat"). The
// same transcript the chat reads, drawn the way Claude Code's terminal draws it, so a task's page can be watched like the
// terminal without opening it:
//
//   > the owner's prompt                         (on a grey band, as the terminal sets a prompt apart)
//   ● Claude's message
//   ● Bash(dotnet test --filter Chat)            (the tool's name and the call, ChatStep.Tool and Detail)
//     └  Passed!  - Failed: 0, Passed: 59        (what it showed: ChatStep.Output, or its one-line Result)
//        … +12 lines
//   ● Update(src\Deskbar.App\ChatStepsView.cs)
//     └  +14 −3
//        + new line                               (an edit's diff, its lines marked + and − as well as tinted)
//
// A STATE IS A SHAPE AND A WORD, NEVER COLOUR ALONE (the owner is colourblind; the Inbox's rule): a finished step's mark is
// ●, a failed one's ✕ with "failed" in its first line, a running one's ○ with "Running…", one that never got a result ◌
// with "no result". The terminal itself tells them apart by colour; the colours are kept as well.
//
// READ ONLY. It is a picture of the session, not a console: nothing typed here reaches Claude, and the comment box under
// it stays the way to write. Deskbar's own `deskbar.cmd task ...` calls are left out, as the chat leaves them out
// (ClaudeChatStream, the owner's ruling for the steps), and the session's to-do list and working line are the docked
// panel's (ChatProgressPanel), which both tabs share.
//
// IT IS UPDATED IN PLACE like the chat's stream (ChatStreamPanel): each item and each step keeps its element while it
// does not change, so a poll every two seconds re-creates only what is new or what got its result.
internal sealed class TerminalPanel : StackPanel
{
    /// <summary>The Tag of the panel, for the tests.</summary>
    internal const string PanelTag = "page-terminal";

    static readonly FontFamily Mono = new("Cascadia Mono, Consolas, Courier New");
    const double Size = 12.5;

    static readonly Brush Green = InboxLook.Green;
    static readonly Brush Red = InboxLook.UsageRed;
    static readonly Brush AddedFill = Frozen(0x1C, 0x33, 0x26);
    static readonly Brush RemovedFill = Frozen(0x3A, 0x1E, 0x22);
    static readonly Brush AddedInk = Frozen(0xB8, 0xF0, 0xCC);
    static readonly Brush RemovedInk = Frozen(0xFF, 0xB3, 0xB3);

    readonly Dictionary<string, (object Said, UIElement Element)> drawn = new(StringComparer.Ordinal);
    readonly TextBlock empty;

    public TerminalPanel()
    {
        Tag = PanelTag;
        empty = Line("Nothing from the session yet.", InboxLook.Ink3);
        AutomationProperties.SetName(this, "Terminal: the session as Claude Code shows it");
    }

    /// <summary>For the tests: how many elements Apply has made in all (an unchanged item makes none).</summary>
    internal int Created { get; private set; }

    /// <summary>Takes the session's items as they are now; <paramref name="live"/> says whether a step with no result is still running.</summary>
    public void Apply(IReadOnlyList<ChatItem> items, bool live)
    {
        var newestRun = items.LastOrDefault(i => i is ChatSteps)?.Id;
        var desired = new List<UIElement>();
        var keep = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
            switch (item)
            {
                case ChatSteps run:
                    var running = live && run.Id == newestRun;
                    foreach (var step in run.Steps.Where(s => !s.Housekeeping))
                        desired.Add(Reuse("step:" + step.Id, (step, running), () => StepOf(step, running), keep));
                    break;
                case ChatMessage message:
                    desired.Add(Reuse("msg:" + message.Id, message, () => MessageOf(message), keep));
                    break;
                case ChatMarker marker:
                    desired.Add(Reuse("mark:" + marker.Id, marker, () => MarkerOf(marker), keep));
                    break;
            }
        foreach (var gone in drawn.Keys.Where(k => !keep.Contains(k)).ToList()) drawn.Remove(gone);
        if (desired.Count == 0) desired.Add(empty);
        // Only a changed list is laid out again: the same elements in the same order leave the children alone.
        if (Children.Count == desired.Count && desired.Select((e, i) => ReferenceEquals(Children[i], e)).All(same => same)) return;
        Children.Clear();
        desired.ForEach(e => Children.Add(e));
    }

    UIElement Reuse(string key, object said, Func<UIElement> make, HashSet<string> keep)
    {
        keep.Add(key);
        if (drawn.TryGetValue(key, out var was) && Equals(was.Said, said)) return was.Element;
        Created++;
        var element = make();
        drawn[key] = (said, element);
        return element;
    }

    // ---- what is drawn -----------------------------------------------------------------------------------------------

    UIElement MessageOf(ChatMessage message)
    {
        if (message.Role == ChatRole.User)
        {
            var words = message.Text + (message.Images > 0 ? $" [{(message.Images == 1 ? "1 picture" : $"{message.Images} pictures")}]" : "");
            var prompt = Line("> " + words, InboxLook.Ink2);
            return new Border { Background = InboxLook.Raised, CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 6, 0, 4), Child = prompt };
        }
        var from = message.Role == ChatRole.Peer ? $"Message from {(message.From.Length > 0 ? message.From : "another session")}: " : "";
        return Bulleted("●", message.IsError ? Red : InboxLook.Ink, from + message.Text, InboxLook.Ink, top: 6);
    }

    UIElement StepOf(ChatStep step, bool running)
    {
        var (mark, markInk, state) = step.Failed ? ("✕", Red, " failed")
            : step.Done ? ("●", Green, "")
            // The Stop button ended the turn while it ran (ChatStep.Stopped, task 1d876eae): no result is coming.
            : step.Stopped ? ("◌", InboxLook.Ink3, " stopped")
            : running ? ("○", InboxLook.Blue, "")
            : ("◌", InboxLook.Ink3, " no result");
        var block = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        var name = TerminalName(step);
        var call = step.Detail.Length > 0 ? $"({step.Detail})" : "";
        var head = new TextBlock { FontFamily = Mono, FontSize = Size, TextWrapping = TextWrapping.Wrap };
        head.Inlines.Add(new System.Windows.Documents.Run(mark + " ") { Foreground = markInk });
        head.Inlines.Add(new System.Windows.Documents.Run(name) { Foreground = InboxLook.Ink, FontWeight = FontWeights.SemiBold });
        head.Inlines.Add(new System.Windows.Documents.Run(call + state) { Foreground = InboxLook.Ink2 });
        block.Children.Add(head);

        // Under the call: what it showed. A running step says so; a finished one shows its output, or its one line when
        // it printed nothing the terminal would list ("Read 260 lines").
        var lines = !step.Done ? [step.Stopped ? "(stopped)" : running ? "Running…" : "(no result)"]
            : step.Output.Length > 0 ? step.Output.Split('\n')
            : step.Result.Length > 0 ? [step.Result]
            : [];
        var diff = step.Tool is "Edit" or "MultiEdit" or "Write" or "NotebookEdit" && step.Output.Length > 0;
        if (diff && step.Result.Length > 0) block.Children.Add(Under(step.Result, InboxLook.Ink3, first: true));
        for (var i = 0; i < lines.Length; i++)
        {
            var text = lines[i];
            var first = i == 0 && !(diff && step.Result.Length > 0);
            if (diff && text.StartsWith('+')) block.Children.Add(Under(text, AddedInk, first, AddedFill));
            else if (diff && text.StartsWith('-')) block.Children.Add(Under("−" + text[1..], RemovedInk, first, RemovedFill));
            else block.Children.Add(Under(text, step.Failed ? RemovedInk : InboxLook.Ink3, first));
        }
        if (step.Done && step.More > 0) block.Children.Add(Under($"… +{step.More} line{(step.More == 1 ? "" : "s")}", InboxLook.Ink3, first: false));
        AutomationProperties.SetName(block, $"{name}{call}{state}");
        return block;
    }

    // The tool's name as the terminal prints it: Edit is "Update", Grep is "Search", an MCP tool its own last part.
    internal static string TerminalName(ChatStep step) => step.Tool switch
    {
        "" => ChatStepIcons.TextOf(step),
        "Edit" or "MultiEdit" => "Update",
        "Grep" or "Glob" => "Search",
        "WebFetch" => "Fetch",
        "WebSearch" => "Web Search",
        "TodoWrite" or "TaskCreate" or "TaskUpdate" => "Update Todos",
        var tool when tool.StartsWith("mcp__", StringComparison.Ordinal) => tool.Split("__").Last(),
        var tool => tool,
    };

    static UIElement MarkerOf(ChatMarker marker) => Line(marker.Kind switch
    {
        ChatMarkerKind.Compacted => "✻ Conversation compacted",
        ChatMarkerKind.KeptWarm => marker.Rounds > 1 ? $"· {marker.Rounds} keep-warm pings" : "· keep-warm ping",
        _ => "⎯ Interrupted by user",
    }, InboxLook.Ink3, top: 4);

    // A bullet and its text, the text's later lines hung under its first.
    static UIElement Bulleted(string mark, Brush markInk, string text, Brush ink, double top)
    {
        var grid = new Grid { Margin = new Thickness(0, top, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var bullet = new TextBlock { Text = mark, FontFamily = Mono, FontSize = Size, Foreground = markInk };
        var body = Line(text, ink);
        Grid.SetColumn(body, 1);
        grid.Children.Add(bullet);
        grid.Children.Add(body);
        return grid;
    }

    // One line under a call: "└ " before the first, indented to match after it.
    static UIElement Under(string text, Brush ink, bool first, Brush? fill = null)
    {
        var line = Line((first ? "└  " : "   ") + text, ink);
        line.TextWrapping = TextWrapping.NoWrap;
        line.TextTrimming = TextTrimming.CharacterEllipsis;
        line.ToolTip = text.Length > 80 ? text : null;
        return new Border { Background = fill, Padding = new Thickness(18, 0, 0, 0), Child = line };
    }

    static TextBlock Line(string text, Brush ink, double top = 0) => new()
    {
        Text = text, FontFamily = Mono, FontSize = Size, Foreground = ink, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0),
    };

    static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Theme.Paint(Color.FromRgb(r, g, b)));
        brush.Freeze();
        return brush;
    }
}
