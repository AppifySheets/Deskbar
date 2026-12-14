using System.Windows;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// Manage's "Main PC" on the GitHub tab (Deskbar task 8875a256; MainPc in Core says what the main PC is). The line is
// MainPc.Describe over what this PC last read (AppState.MainPcId and friends), redrawn on every state change, so a read that
// finds another PC main, or `main-pc this` through the pipe, shows here while Manage is open. The button hands the work to
// the app (App.MakeThisPcMain, the same helper `main-pc this` uses) and is off while that runs, while this PC already is the
// main one, and on a PC that runs sessions for another one (never main).
public partial class ManageWindow
{
    readonly Func<Task<Result<string>>>? makeMainPc;

    // True while a "Make this PC the main one" is out, so a second click cannot write the gist twice.
    bool makingMainPc;

    void StartMainPc()
    {
        ShowMainPc();
        var watch = manager.StateChanged.Subscribe(_ => Dispatcher.InvokeAsync(ShowMainPc));
        Closed += (_, _) => watch.Dispose();
    }

    void ShowMainPc()
    {
        // The stored id only, never manager.MachineId(): that mints and persists an id when there is none, so opening
        // Manage wrote state.json (the "opening Manage writes nothing" tests turned main red). A PC with no id yet cannot be
        // the main one either, since a gist mark never carries Guid.Empty (MainPc reads such a mark as none).
        var me = manager.State.MachineId ?? Guid.Empty;
        MainPcText.Text = MainPc.Describe(manager.State, me);
        MainPcButton.IsEnabled = makeMainPc is not null && !makingMainPc
            && MainPc.CanBeMain(manager.State).IsSuccess
            && manager.State.MainPcId != me;
    }

    async void OnMakeMainPc(object s, RoutedEventArgs e)
    {
        if (makeMainPc is null || makingMainPc) return;
        makingMainPc = true;
        ShowMainPc();
        try
        {
            (await makeMainPc()).TapError(Complain);
        }
        catch (Exception ex)
        {
            // async void: an exception here would end the app. The helper answers failures as Results; this is the net.
            Complain($"The main PC could not be set: {ex.Message}");
        }
        finally
        {
            makingMainPc = false;
            ShowMainPc();
        }
    }
}
