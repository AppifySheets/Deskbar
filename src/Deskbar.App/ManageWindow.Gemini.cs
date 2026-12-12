using System.Windows.Controls;
using CSharpFunctionalExtensions;
using Deskbar.Core.Voice;
using Deskbar.Windows.Voice;

namespace Deskbar.App;

// VOICE NOTES' GEMINI SETTING in Manage's "Voice notes" section (docs/superpowers/specs/2026-12-12-voice-notes-design.md,
// "Settings"; pull request 2). Kept in its own file so the section's other settings can change beside it without the two
// meeting in one method.
//
//   The combo     AppState.VoiceGemini: Georgian notes only (the default), Every note, Never. Each item's Tag is the word
//                 `voice-gemini` takes, so the box and the pipe read one table (VoiceRoute.GeminiFromWord), and the items
//                 are in the enum's order, so the stored value is the index.
//   The CLI line  whether Google's Gemini CLI was found (GeminiEngine.Find), looked up when the window opens, on the pool:
//                 the look walks every PATH folder, and the window must not wait on a slow network drive for it. Without
//                 the CLI every note goes to Whisper, which the line says along with how to install it.
//
// The line above the CLI's (XAML) says plainly that those recordings go to Google under the user's own Google sign-in.
public partial class ManageWindow
{
    // Called from the constructor, after the section's other settings are set.
    void StartVoiceGemini()
    {
        // SetVoiceGemini writes nothing for a value already stored, so the selection this raises while the window fills is
        // harmless.
        VoiceGeminiBox.SelectedIndex = (int)manager.State.VoiceGemini;
        VoiceGeminiFound.Text = "Looking for the Gemini CLI…";
        Task.Run(GeminiEngine.Find).ContinueWith(found => Dispatcher.BeginInvoke(() =>
            VoiceGeminiFound.Text = found.IsCompletedSuccessfully && found.Result is { HasValue: true } path
                ? $"Gemini CLI found: {path.Value}"
                : "Gemini CLI not found, so every note goes to Whisper. To use Gemini, install it with "
                  + "\"npm install -g @google/gemini-cli\" and run \"gemini\" once to sign in with your Google account."),
            TaskScheduler.Default);
    }

    // Voice notes' Gemini setting (AppState.VoiceGemini). Nothing chosen (the window still filling) changes nothing.
    void OnVoiceGeminiChanged(object s, SelectionChangedEventArgs e)
    {
        if (VoiceGeminiBox.SelectedItem is ComboBoxItem { Tag: string word } && VoiceRoute.GeminiFromWord(word) is { HasValue: true } gemini)
            manager.SetVoiceGemini(gemini.Value).TapError(Complain);
    }
}
