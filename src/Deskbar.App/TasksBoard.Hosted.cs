using Deskbar.Core.Remote;

namespace Deskbar.App;

// THE SESSIONS THIS PC RUNS FOR ANOTHER PC, on the board (Deskbar task ee0bf0c4): the App hands in RemoteHosting's view
// (HostedSessions) and calls Refresh when it changes; the view carries it as Hosted, and the window draws it after the
// owner's own lines (TasksWindow.Hosted.cs). The bar's summary line opens the panel on it (ShowHosted).
public sealed partial class TasksBoard
{
    /// <summary>What this PC runs for the paired client (RemoteHosting.View); null where nothing is hosted.</summary>
    internal Func<HostedView>? HostedSessions { get; set; }

    /// <summary>
    /// The bar's hosted summary line was clicked: the panel shown on its Claude tab, scrolled to the hosted section. Stats
    /// steps aside, as a server chip's click makes it (ShowOnServer), or the click would change nothing visible.
    /// </summary>
    public void ShowHosted()
    {
        Show();
        statsShown = false;
        Refresh();
        window.ShowHostedSection();
    }
}

internal sealed partial record TasksView
{
    /// <summary>The sessions this PC runs for another PC (task ee0bf0c4), null when there are none to show.</summary>
    public HostedView? Hosted { get; init; }
}
