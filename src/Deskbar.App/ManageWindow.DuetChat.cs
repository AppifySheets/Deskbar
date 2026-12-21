using CSharpFunctionalExtensions;
using System.Windows;

namespace Deskbar.App;

// Manage's "Claude Duet chat" box (Deskbar-reports #174 and #175; AppState.DuetChatId, DuetChat in Core): the id of the
// user's Duet chat, which the project assistants send what needs the user. Saved on Enter, when the box loses focus, and when Settings
// closes with the box still focused (closing raises no LostFocus); a pasted link is kept as its id, an empty box turns the
// messages off. It works as the team intake box does (ManageWindow.Intake.cs): it
// follows the setting while Manage is open, but not while the user types in it or fixes a refused text.
public partial class ManageWindow
{
    // True from a refused save until the box next shows the stored value.
    bool duetChatSaveFailed;

    void StartDuetChat()
    {
        ShowDuetChat();
        var watch = manager.StateChanged.Subscribe(_ => Dispatcher.InvokeAsync(() =>
        {
            var keepsInvalidText = duetChatSaveFailed && DuetChatBox.Text != StoredDuetChat();
            if (!DuetChatBox.IsKeyboardFocusWithin && !keepsInvalidText) ShowDuetChat();
        }));
        Closed += (_, _) =>
        {
            watch.Dispose();
            // Only what was typed and never left; a text that is no address is dropped with the window.
            if (DuetChatBox.Text != StoredDuetChat()) manager.SetDuetChat(DuetChatBox.Text);
        };
    }

    string StoredDuetChat() => manager.State.DuetChatId ?? "";

    void ShowDuetChat()
    {
        duetChatSaveFailed = false;
        DuetChatBox.Text = StoredDuetChat();
    }

    void OnDuetChatLostFocus(object s, RoutedEventArgs e) => SaveDuetChat();

    void OnDuetChatKeyDown(object s, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        e.Handled = true;
        SaveDuetChat();
    }

    void SaveDuetChat() =>
        manager.SetDuetChat(DuetChatBox.Text)
            .Tap(ShowDuetChat)
            .TapError(error =>
            {
                duetChatSaveFailed = true;
                Complain(error);
            });
}
