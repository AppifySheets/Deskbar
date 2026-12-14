using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE MCP SERVERS' CHECKBOX CARD (Deskbar task 8495fd3e; Petre picked "Checkbox card" over typed names). When a session of
// the task waits at its start on Claude Code's approval of the project's MCP servers, Deskbar asks on the task with two
// buttons that answer for every server at once (McpQuestion). Claude Code's own dialog in a terminal lets the person tick
// each server, so the task's page now docks this card above the comment box, as the permission card is docked
// (DockBottom): one row per server that waits, each with a square mark, all ticked to begin with, and "Start with the
// ticked", which saves the ticked servers as approved and the others as refused in the folder's
// .claude\settings.local.json and starts the session again (McpQuestions.Pick, McpAnswer.Only).
//
// WHEN IT SHOWS: while the task's question is Deskbar's MCP question and Deskbar knows the servers it is about
// (TasksWindowActions.McpServersOf, McpQuestions.ServersOf: read from the folder here, sent on the waiting row by a server
// that takes a pick). Without names there is no card, and the question's two buttons answer as before.
//
// THE TICKS live in this window by task (mcpUnticked keeps the unticked names, so a server that newly waits starts ticked,
// as every server does) and repaint only the card's rows, so a tick does not redraw the page. They outlive the card while
// an answer is carried out, so a pick that fails comes back as it was. The redraw signature carries
// the server list (McpSignature), so a server decided meanwhile in a terminal drops off the card. The same arming delay as
// the permission card guards the rows and the button, so a click meant for what was under the pointer when the card
// appeared does not land on it; Space does nothing on them, Tab and Enter work, as on the permission card.
public partial class TasksWindow
{
    internal const string McpCardTag = "mcp-card";
    internal const string McpServerTag = "mcp-server";
    internal const string McpStartText = "Start with the ticked";

    // The servers unticked on each task's card, and the one line said after a failed click, by task.
    readonly Dictionary<Guid, HashSet<string>> mcpUnticked = [];
    readonly Dictionary<Guid, string> mcpNote = [];

    IReadOnlyList<string> McpServersOfTask(Guid id) => Actions?.McpServersOf?.Invoke(id) ?? [];

    // Part of the page's redraw signature: the servers on the card and the note.
    string McpSignature(Guid id) => $"|mcp:{string.Join(',', McpServersOfTask(id))}|{mcpNote.GetValueOrDefault(id)}";

    // The arming key of a task's card in permissionShownAt (the permission card's own clock, ArmTime).
    static string McpSlot(Guid id) => $"mcp:{id:N}";

    /// <summary>The task's checkbox card, docked at the page's bottom, or null when there is none (see the header).</summary>
    FrameworkElement? McpCard(Guid id)
    {
        var servers = McpServersOfTask(id);
        if (servers.Count == 0)
        {
            // The question is gone (answered, settled) or an answer is being carried out: its clock and note go. The ticks
            // stay, so a pick that failed in the background comes back as the person left it (review of task 8495fd3e);
            // names no longer offered are dropped from them on the next draw.
            mcpNote.Remove(id);
            permissionShownAt.Remove(McpSlot(id));
            return null;
        }
        var slot = McpSlot(id);
        if (!permissionShownAt.ContainsKey(slot)) permissionShownAt[slot] = ClickClock();
        var unticked = mcpUnticked.TryGetValue(id, out var kept) ? kept : mcpUnticked[id] = [];
        // A name no longer offered is no longer remembered, so it starts ticked if it comes back.
        unticked.RemoveWhere(name => !servers.Contains(name, StringComparer.Ordinal));
        bool Arming() => ClickIgnored() || ClickClock() - permissionShownAt.GetValueOrDefault(slot) < ArmTime;

        var card = new StackPanel();
        card.Children.Add(Row(InboxMarks.Icon("ask", 14, InboxLook.Amber, InboxLook.Surface),
            Text("PICK THE PROJECT'S MCP SERVERS", 11, InboxLook.Amber, FontWeights.SemiBold)));
        card.Children.Add(Text("Tick the servers this session may run; the others start off. Deskbar saves the pick in the folder's "
            + ".claude\\settings.local.json, as Claude Code's own question does, and starts the session again.",
            12.5, InboxLook.Ink2, margin: new Thickness(0, 6, 0, 6)).Wrapped());

        // The button is made first so each tick can update its count.
        var startFace = Text(McpStartText, 12.5, InboxLook.Background, FontWeights.SemiBold);
        var start = InboxButton(startFace, McpStartText,
            () => PickMcp(id, servers.Where(name => !unticked.Contains(name)).ToList()), new Thickness(12, 5, 12, 6),
            InboxLook.Ink, 12, ignoredWhen: Arming);
        start.Margin = new Thickness(0, 0, 6, 4);
        start.Focusable = true;
        start.IsTabStop = true;
        start.PreviewKeyDown += (_, e) => { if (e.Key == Key.Space) e.Handled = true; };
        start.PreviewKeyUp += (_, e) => { if (e.Key == Key.Space) e.Handled = true; };

        // Tick all or none in one click, worded for what it will do.
        // Its press is set once the rows exist (it repaints them), so the button can be made here, before them.
        var flipPress = () => { };
        var flipFace = Text("", 12.5, InboxLook.Ink, FontWeights.SemiBold);
        var flip = InboxButton(flipFace, "Tick all", () => flipPress(), new Thickness(12, 5, 12, 6),
            InboxLook.Raised, 12, InboxLook.StrongLine, ignoredWhen: Arming);
        flip.Margin = new Thickness(0, 0, 6, 4);

        var rows = new StackPanel();
        void Paint()
        {
            rows.Children.Clear();
            foreach (var name in servers) rows.Children.Add(McpServerRow(name, !unticked.Contains(name), Arming, () =>
            {
                if (!unticked.Remove(name)) unticked.Add(name);
                Paint();
            }));
            var ticked = servers.Count - unticked.Count;
            var words = ticked == servers.Count ? $"{McpStartText} (all {ticked})" : ticked == 0 ? $"{McpStartText} (none)" : $"{McpStartText} ({ticked} of {servers.Count})";
            startFace.Text = words;
            AutomationProperties.SetName(start, words);
            var all = unticked.Count > 0;
            flipFace.Text = all ? "Tick all" : "Untick all";
            AutomationProperties.SetName(flip, all ? "Tick all" : "Untick all");
        }
        flipPress = () =>
        {
            if (unticked.Count > 0) unticked.Clear();
            else unticked.UnionWith(servers);
            Paint();
        };
        Paint();
        card.Children.Add(rows);

        if (mcpNote.GetValueOrDefault(id) is { } note)
            card.Children.Add(Text(note, 12, InboxLook.Ink2, margin: new Thickness(0, 4, 0, 0)).Wrapped());
        var buttons = new WrapPanel { Margin = new Thickness(0, 9, 0, 0) };
        buttons.Children.Add(start);
        buttons.Children.Add(flip);
        card.Children.Add(buttons);

        var frame = new Border
        {
            Tag = McpCardTag,
            Background = InboxLook.Surface,
            BorderBrush = InboxLook.AskEdge,
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12, 10, 12, 11),
            Margin = new Thickness(10, 6, 10, 8),
            Child = card,
        };
        AutomationProperties.SetName(frame, "Pick the project's MCP servers");
        return frame;
    }

    // One server's row: a square mark, filled when ticked, and the name; a click flips it.
    Button McpServerRow(string name, bool ticked, Func<bool> arming, Action flip)
    {
        var mark = new Border
        {
            Width = 14,
            Height = 14,
            CornerRadius = new CornerRadius(3),
            BorderThickness = new Thickness(1.5),
            BorderBrush = ticked ? InboxLook.Blue : InboxLook.Ink3,
            Margin = new Thickness(0, 1, 9, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Child = ticked
                ? new Border
                {
                    Width = 7, Height = 7, CornerRadius = new CornerRadius(1.5),
                    Background = InboxLook.Blue, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                }
                : null,
        };
        var line = new DockPanel();
        DockPanel.SetDock(mark, Dock.Left);
        line.Children.Add(mark);
        line.Children.Add(Text(name, 12.5, InboxLook.Ink).Wrapped());
        var button = InboxButton(line, name, flip, new Thickness(10, 6, 10, 6),
            ticked ? InboxLook.RaisedHot : InboxLook.Raised, 10, ticked ? InboxLook.Blue : null, ignoredWhen: arming);
        button.Tag = McpServerTag;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Margin = new Thickness(0, 0, 0, 4);
        button.Focusable = true;
        button.IsTabStop = true;
        button.PreviewKeyDown += (_, e) => { if (e.Key == Key.Space) e.Handled = true; };
        AutomationProperties.SetName(button, $"{name}, {(ticked ? "ticked" : "not ticked")}");
        return button;
    }

    // The click on "Start with the ticked": carried out as the question's buttons are (McpQuestions.Pick); a refusal stays
    // on the card as its note, and the card stays for another try.
    void PickMcp(Guid id, IReadOnlyList<string> ticked)
    {
        if (Actions?.PickMcp?.Invoke(id, ticked) is not { } result) return;
        if (result.IsFailure) mcpNote[id] = result.Error;
        else mcpNote.Remove(id);
        if (latest is not null) Draw(latest);
    }
}
