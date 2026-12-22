using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE PAGE'S CHAT | TERMINAL SWITCH (task e89c5fa8, option B: "B and all of A in chat"). A task page that follows a session
// gets two tabs under its header: Chat, the page as it always was, and Terminal, the session drawn the way Claude Code's
// terminal draws it (TerminalPanel). Only what sits in the page's scroller changes: the header, the to-do card, the working
// line and the comment box stay where they are under both tabs, so a reply can be written while the terminal is watched.
//
// The choice belongs to the window, not the task: a window showing Terminal shows it for the next task's page too, as a
// terminal user would expect, and goes back to Chat only when pressed. It is not saved across restarts. A page with no
// session to read has no tabs and is always the chat.
//
// The page is still built whole under Terminal (PageBody): the comment box is made while the thread is drawn, and the
// chat's stream keeps its place for when Chat is pressed again. The terminal only takes the scroller's place.
public partial class TasksWindow
{
    internal const string PageTabsTag = "page-tabs";

    bool terminalView;
    TerminalPanel? terminal;

    /// <summary>For the tests: whether the page shows the terminal, and the terminal drawn.</summary>
    internal bool TerminalShown => terminalView;

    internal TerminalPanel? TerminalOf => terminal;

    // Whether the page of `task` follows a session's transcript: only then are there two tabs.
    bool FollowsSession(Guid task) =>
        transcript is { Task: { } followed } poll && followed == task && poll.Source.Kind != ChatSourceKind.None;

    // Part of the page's redraw signature (InboxPageSignature): a press on a tab draws the page again.
    string TerminalSignature => terminalView ? "|terminal" : "";

    // The two tabs under the header, null for a page with no session.
    UIElement? PageTabs(Guid task)
    {
        if (!FollowsSession(task)) return null;
        var strip = new StackPanel { Tag = PageTabsTag, Orientation = Orientation.Horizontal, Margin = new Thickness(12, 0, 12, 0) };
        strip.Children.Add(Tab("Chat", !terminalView, () => ShowTerminal(false)));
        strip.Children.Add(Tab("Terminal", terminalView, () => ShowTerminal(true)));
        return new Border { BorderBrush = InboxLook.Hairline, BorderThickness = new Thickness(0, 0, 0, 1), Child = strip };
    }

    Button Tab(string words, bool chosen, Action press)
    {
        var text = new TextBlock
        {
            Text = words, FontSize = 13, Foreground = chosen ? InboxLook.Ink : InboxLook.Ink3,
            FontWeight = chosen ? FontWeights.SemiBold : FontWeights.Normal,
        };
        // The chosen tab is underlined and bold: a shape and a weight, not a colour alone.
        var under = new Border
        {
            Child = text, Padding = new Thickness(10, 6, 10, 5),
            BorderBrush = chosen ? InboxLook.Blue : Brushes.Transparent, BorderThickness = new Thickness(0, 0, 0, 2),
        };
        var button = Flat(under, words, press, new Thickness(0));
        button.Background = Brushes.Transparent;
        button.Focusable = true;
        AutomationProperties.SetHelpText(button, chosen ? $"{words}, shown" : $"Show the {words.ToLowerInvariant()}");
        return button;
    }

    void ShowTerminal(bool on)
    {
        if (terminalView == on) return;
        terminalView = on;
        // The page opens at its end under the other tab, as a page does when opened (HeldPlace keeps a place only per tab).
        pageScrolledFor = null;
        pageHold = null;
        RedrawInbox();
    }

    // What the page's scroller holds: the terminal under Terminal for a page with a session, the page's body otherwise.
    UIElement PageContent(Guid task, FrameworkElement body)
    {
        if (!terminalView || !FollowsSession(task) || transcript is not { } poll) return body;
        terminal ??= new TerminalPanel();
        // The same panel moves into each rebuilt page, as the chat's stream does, so its drawn items are kept.
        if (terminal.Parent is Border old) old.Child = null;
        terminal.Apply(poll.Latest?.Items ?? [], poll.Source.Kind == ChatSourceKind.Live);
        return new Border
        {
            Background = TerminalGround, CornerRadius = new CornerRadius(8), BorderBrush = InboxLook.Hairline, BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 8, 12, 10), Margin = new Thickness(10, 8, 10, 8), VerticalAlignment = VerticalAlignment.Bottom,
            Child = terminal,
        };
    }

    // The terminal's ground: the steps block's recess (ChatStepsView), a shade under the Inbox's own.
    static readonly Brush TerminalGround = FrozenGround();

    static Brush FrozenGround()
    {
        var brush = new SolidColorBrush(Theme.Paint(Color.FromRgb(0x0C, 0x0F, 0x14)));
        brush.Freeze();
        return brush;
    }

    // A poll's news reaches the terminal too, when it is the one shown.
    void ApplyTerminal()
    {
        if (!terminalView || terminal is null || transcript is not { } poll || terminal.Parent is null) return;
        terminal.Apply(poll.Latest?.Items ?? [], poll.Source.Kind == ChatSourceKind.Live);
    }
}
