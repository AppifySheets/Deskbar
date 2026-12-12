using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Deskbar.Core.Remote;

namespace Deskbar.App;

// THE BAR'S LINE FOR THE SESSIONS THIS PC RUNS FOR ANOTHER PC (Deskbar task ee0bf0c4, option B of the mockup
// https://claude.ai/artifact/SKH4evjdkdVKHEetG9RoEu; Petre: "1-b"). A PC that is also a session server is someone's own
// desktop, and its owner should see what Deskbar runs on it for another PC, without those sessions taking the room their
// own tasks need: a floating bar shows three lines, and an evening of hosted sessions would push the owner's tasks out of
// sight. So it is ONE quiet line at the top of the Inbox footer, under the owner's lines and above the usage line:
//
//   ○ 2 sessions for DESKTOP-EUMPUNP · 1 working · 3.5 GB
//
// its words HostedView.Summary, its mark filled while any of them works, its tooltip the sessions' titles one per line. A
// click opens the tasks panel on the hosted section (OpenHosted, TasksBoard.ShowHosted). It shows only while a hosted
// session runs or starts, and only in the Inbox look (the old look has no footer row to put it in). Read-only, like the
// panel's rows: no menu.
public partial class FloatingBar
{
    /// <summary>What this PC runs for the paired client (RemoteHosting.View); null, or no live session, shows no line.</summary>
    internal Func<HostedView>? HostedSessions { get; init; }

    /// <summary>The line's click: the tasks panel on the hosted section (TasksBoard.ShowHosted). Null, the click does nothing.</summary>
    internal Action? OpenHosted { get; init; }

    internal const string HostedLineName = "Sessions for another PC";

    Button? hostedLine;
    TextBlock? hostedWords;
    System.Windows.Shapes.Ellipse? hostedMark;

    // Built once with the footer (InboxFooterRow), collapsed until a paint finds a live hosted session.
    UIElement HostedFooterLine()
    {
        hostedMark = new System.Windows.Shapes.Ellipse
        {
            Width = 8, Height = 8, StrokeThickness = 1.4, Stroke = InboxLook.Blue, Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        hostedWords = new TextBlock
        {
            FontSize = Text(8.5), Foreground = InboxLook.Ink2, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
        };
        var content = new StackPanel { Orientation = Orientation.Horizontal, Children = { hostedMark, hostedWords } };
        hostedLine = TaskButton(HostedLineName, content, () => OpenHosted?.Invoke(), ignoredWhen: TaskClickIgnored);
        hostedLine.Template = InboxFooterButtonTemplate;
        hostedLine.Background = System.Windows.Media.Brushes.Transparent;
        hostedLine.Padding = new Thickness(4, 2, 4, 2);
        hostedLine.Margin = new Thickness(0, 0, 0, 4);
        hostedLine.HorizontalAlignment = HorizontalAlignment.Stretch;
        hostedLine.HorizontalContentAlignment = HorizontalAlignment.Left;
        hostedLine.Visibility = Visibility.Collapsed;
        return hostedLine;
    }

    /// <summary>The hosted sessions changed (RemoteHosting.Shown, on the UI thread): the footer is painted again.</summary>
    internal void RepaintHosted() => PaintInboxFooterLook();

    // The line as the view says now; whether it shows. Called from PaintInboxFooterLook, which decides the footer's own
    // visibility from it too.
    bool PaintHosted()
    {
        if (hostedLine is null || hostedWords is null || hostedMark is null) return false;
        var view = HostedSessions?.Invoke() ?? HostedView.Empty;
        var summary = view.Summary();
        hostedLine.Visibility = InboxBarOn && summary.HasValue ? Visibility.Visible : Visibility.Collapsed;
        if (summary.HasNoValue) return false;
        hostedWords.Text = summary.Value;
        hostedWords.FontSize = Text(8.5);
        var working = view.Live.Any(l => l.Running && l.Busy);
        hostedMark.Fill = working ? InboxLook.Blue : System.Windows.Media.Brushes.Transparent;
        hostedLine.ToolTip = $"Deskbar runs these on this PC for {view.ClientName}; the tasks are theirs and read-only here:\n"
            + string.Join("\n", view.Live.Select(l => $"• {l.Title}{(l.StatusLine.Length > 0 ? $" · {l.StatusLine}" : "")}"))
            + "\nClick to see them in the tasks panel.";
        AutomationProperties.SetItemStatus(hostedLine, working ? "working" : "idle");
        return InboxBarOn;
    }

    /// <summary>For the tests: the hosted line's words as shown, "" while it does not show.</summary>
    internal string HostedLineWords =>
        inboxFooter is { Visibility: Visibility.Visible } && hostedLine is { Visibility: Visibility.Visible } ? hostedWords?.Text ?? "" : "";
}
