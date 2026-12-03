using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using System.Windows;

namespace Deskbar.App;

// THE TOOLS CLAUDE SESSIONS NEED, in Manage's settings (Deskbar task eb28fb28; ToolSetup in Core says what each is for and
// how it installs without an administrator). One line per tool, found or missing, and "Install what is missing", which
// opens the same setup window a clicked start offers (ClaudeTaskActions.InstallTools), in the home folder and with no task.
// Petre's pick A: installing happens when someone asks for it, here or at a start, never on its own at Deskbar's start.
//
// The lines are looked up again whenever the window is activated, so coming back from the setup's terminal shows what it
// installed. A look is file checks only (ToolLocator), cheap enough for that.
public partial class ManageWindow
{
    /// <summary>
    /// What the tools part does: which tools are missing now (ToolLocator.Missing), and the install, a failure carrying why
    /// no window opened.
    /// </summary>
    public sealed record ToolActions(Func<IReadOnlyList<SetupTool>> Missing, Func<Result> Install);

    readonly ToolActions? tools;

    // Set once the button opened a setup window: the button then stays disabled while this Manage window is open, so a
    // second click cannot start a second install beside the first (review). Reopening Manage offers it again.
    bool installOpened;

    void ShowTools()
    {
        if (tools is null)
        {
            ToolsStatus.Visibility = Visibility.Collapsed;
            ToolsInstallRow.Visibility = Visibility.Collapsed;
            return;
        }
        var missing = tools.Missing();
        ToolsStatus.Text = "Tools the sessions use:\n" + string.Join("\n", ToolSetup.All.Select(tool =>
            $"{ToolSetup.Name(tool)}, for {ToolSetup.Purpose(tool)}: {(missing.Contains(tool) ? "missing" : "found")}"));
        ToolsInstallRow.Visibility = missing.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ToolsInstallButton.IsEnabled = !installOpened;
    }

    void OnInstallTools(object s, RoutedEventArgs e) =>
        tools?.Install()
            .Tap(() =>
            {
                installOpened = true;
                ToolsInstallButton.IsEnabled = false;
            })
            .TapError(Complain);
}
