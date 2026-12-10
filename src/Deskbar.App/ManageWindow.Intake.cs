using CSharpFunctionalExtensions;
using System.Windows;

namespace Deskbar.App;

// Manage's "Team intake" box (PR comment watch part 2, docs/superpowers/specs/2026-12-09-pr-comment-watch-design.md, "team
// intake"; AppState.TeamIntakeRepos). One "owner/repo" per line; the Claude inbox (App.Inbox.cs) reads the setting fresh
// every tick, so a change counts from the next minute.
//
// SAVED ON LOSING FOCUS, not on every keystroke: a half-typed "gepha-geo/ecom-" would otherwise be stored and asked about
// for a minute. Through WorkspaceManager.SetTeamIntakeRepos, which normalises it (TeamIntake.Normalised: trimmed, blanks
// and duplicates in any case dropped); the box then shows the tidy list. A line that is not owner/repo refuses the whole
// save with a message naming it, and the box keeps what was typed so it can be fixed rather than retyped.
//
// The box follows the setting while Manage is open, so `intake add` through the pipe shows here; but not while it has the
// keyboard, where the user may be typing, and not after a refused save while the text still differs from the stored list:
// that text is what the user is fixing, and an unrelated redraw (any state change) must not silently replace it.
public partial class ManageWindow
{
    // True from a refused save until the box next matches the stored list (a good save, or the text edited back).
    bool teamIntakeSaveFailed;

    void StartTeamIntake()
    {
        ShowTeamIntake();
        var watch = manager.StateChanged.Subscribe(_ => Dispatcher.InvokeAsync(() =>
        {
            var keepsInvalidText = teamIntakeSaveFailed && TeamIntakeBox.Text != StoredTeamIntake();
            if (!TeamIntakeBox.IsKeyboardFocusWithin && !keepsInvalidText) ShowTeamIntake();
        }));
        Closed += (_, _) => watch.Dispose();
    }

    string StoredTeamIntake() => string.Join(Environment.NewLine, manager.State.TeamIntakeRepos);

    void ShowTeamIntake()
    {
        teamIntakeSaveFailed = false;
        TeamIntakeBox.Text = StoredTeamIntake();
    }

    void OnTeamIntakeLostFocus(object s, RoutedEventArgs e) =>
        manager.SetTeamIntakeRepos(TeamIntakeBox.Text.Split('\n'))
            .Tap(ShowTeamIntake)
            .TapError(error =>
            {
                teamIntakeSaveFailed = true;
                Complain(error);
            });
}
