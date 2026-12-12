using CSharpFunctionalExtensions;
using Deskbar.Core.Voice;

namespace Deskbar.Core.Control;

// VOICE NOTES' SETTINGS BY PIPE (docs/superpowers/specs/2026-12-12-voice-notes-design.md, "Settings"). Every setting in
// Manage has a remote twin calling the same WorkspaceManager method (CLAUDE.md, the control pipe), so these are
// Manage's "Voice notes" section:
//
//   voice-language [detect|english|georgian|status]   which language a note is in, or Detect to let Whisper choose
//   voice-keep [on|off|status]                        keep each recording with its task, or delete it once transcribed
//   voice-microphone [list|default|<name>|status]     which microphone a note records from (Deskbar task 7387962b)
//   voice-gemini [georgian|always|never|status]       which notes Google's Gemini CLI writes down instead of Whisper
//   voice-screens [on|off|status]                     keep screenshots taken while a note is spoken (same task)
//
// No word, or status, says what is set. Anything else is a usage error that changes nothing. Recording itself has no
// twin: it needs a person at the microphone, and a pipe command that switched a microphone on would be a strange door.
public sealed partial class RemoteControl
{
    ControlReply VoiceLanguageCommand(string word) =>
        word.Trim().ToLowerInvariant() is "" or "status"
            ? Success(DescribeVoiceLanguage())
            : VoiceRoute.FromWord(word) is { HasValue: true } language
                ? Reply(manager.SetVoiceLanguage(language.Value), DescribeVoiceLanguage)
                : ControlReply.Fail(ControlUsage.LineFor("voice-language"));

    object DescribeVoiceLanguage() => new { voiceLanguage = VoiceRoute.WordFor(manager.State.VoiceLanguage) };

    ControlReply VoiceKeepCommand(string word) =>
        word.ToLowerInvariant() switch
        {
            "on" or "true" or "yes" => Reply(manager.SetVoiceKeepRecordings(true), DescribeVoiceKeep),
            "off" or "false" or "no" => Reply(manager.SetVoiceKeepRecordings(false), DescribeVoiceKeep),
            "" or "status" => Success(DescribeVoiceKeep()),
            _ => ControlReply.Fail(ControlUsage.LineFor("voice-keep")),
        };

    object DescribeVoiceKeep() => new { voiceKeep = manager.State.VoiceKeepRecordings ? "on" : "off" };

    ControlReply VoiceScreensCommand(string word) =>
        word.ToLowerInvariant() switch
        {
            "on" or "true" or "yes" => Reply(manager.SetVoiceScreenshots(true), DescribeVoiceScreens),
            "off" or "false" or "no" => Reply(manager.SetVoiceScreenshots(false), DescribeVoiceScreens),
            "" or "status" => Success(DescribeVoiceScreens()),
            _ => ControlReply.Fail(ControlUsage.LineFor("voice-screens")),
        };

    object DescribeVoiceScreens() => new { voiceScreens = manager.State.VoiceScreenshots ? "on" : "off" };

    // `voice-microphone`: list shows what Windows has (and which is picked); default or a name sets it through
    // MicrophonePick, which refuses a word matching no microphone or several. A picked microphone that is unplugged
    // stays picked: status still names it, with present false, so a script sees why notes fail.
    ControlReply VoiceMicrophoneCommand(string word) =>
        word.Trim().ToLowerInvariant() switch
        {
            "" or "status" => Success(DescribeVoiceMicrophone()),
            "list" => Success(new
            {
                microphones = Microphones().Select(m => new { name = m.Name, id = m.Id, picked = manager.State.VoiceMicrophone?.Id == m.Id }),
            }),
            _ => PickMicrophone(MicrophonePick.Resolve(Microphones(), word)),
        };

    ControlReply PickMicrophone(Result<Maybe<Microphone>> picked) =>
        picked.IsSuccess
            ? Reply(manager.SetVoiceMicrophone(picked.Value.GetValueOrDefault()), DescribeVoiceMicrophone)
            : ControlReply.Fail(picked.Error);

    IReadOnlyList<Microphone> Microphones() => microphones?.Invoke() ?? [];

    object DescribeVoiceMicrophone() => manager.State.VoiceMicrophone is { } picked
        ? new { voiceMicrophone = picked.Name, id = (string?)picked.Id, present = (bool?)Microphones().Any(m => m.Id == picked.Id) }
        : new { voiceMicrophone = "default", id = (string?)null, present = (bool?)null };
    ControlReply VoiceGeminiCommand(string word) =>
        word.Trim().ToLowerInvariant() is "" or "status"
            ? Success(DescribeVoiceGemini())
            : VoiceRoute.GeminiFromWord(word) is { HasValue: true } gemini
                ? Reply(manager.SetVoiceGemini(gemini.Value), DescribeVoiceGemini)
                : ControlReply.Fail(ControlUsage.LineFor("voice-gemini"));

    object DescribeVoiceGemini() => new { voiceGemini = VoiceRoute.WordFor(manager.State.VoiceGemini) };
}
