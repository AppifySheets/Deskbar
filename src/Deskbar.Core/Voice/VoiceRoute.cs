using CSharpFunctionalExtensions;

namespace Deskbar.Core.Voice;

// WHERE A VOICE NOTE'S WORDS COME FROM. Design: docs/superpowers/specs/2026-12-12-voice-notes-design.md, "Where the
// words come from".
//
// Manage's Language setting (AppState.VoiceLanguage) either pins the language or leaves it to detection. Detection is
// Whisper's own, restricted to the two languages the owner speaks (DetectLanguageWithProbability with "en" and "ka"),
// and it costs a pass about as long as the transcription itself, which is why pinning the language skips it.
//
// THE ENGINE. Pull request 1 has one: Whisper, on this PC, with the language decided here. Pull request 2 adds Gemini
// (through Google's own CLI, on the owner's subscription) for Georgian, and the choice of engine moves in here with its
// setting, so the boxes and the recorder never learn about it. Until then a note detected or pinned as Georgian is
// transcribed by Whisper with the language pinned to "ka". Pure, so the tests settle the table.

/// <summary>Manage's Language setting for voice notes. Stored by name in state.json (JsonStringEnumConverter).</summary>
public enum VoiceLanguage
{
    /// <summary>Whisper decides between English and Georgian for each note (the default).</summary>
    Detect,

    /// <summary>Every note is English: no detection pass.</summary>
    English,

    /// <summary>Every note is Georgian: no detection pass.</summary>
    Georgian,
}

/// <summary>Which engine makes a note's words. Whisper only until pull request 2 adds Gemini.</summary>
public enum VoiceEngine
{
    Whisper,
}

/// <summary>The route a note takes: the engine, and the language code that engine is told (Whisper's "en" or "ka").</summary>
public sealed record VoiceRoute(VoiceEngine Engine, string Language)
{
    /// <summary>English's code, as Whisper names it.</summary>
    public const string English = "en";

    /// <summary>Georgian's code, as Whisper names it.</summary>
    public const string Georgian = "ka";

    /// <summary>The only languages detection chooses between, in Whisper's codes.</summary>
    public static IReadOnlyList<string> Candidates { get; } = [English, Georgian];

    /// <summary>Whether the setting leaves the language to a detection pass before the words are made.</summary>
    public static bool NeedsDetection(VoiceLanguage setting) => setting == VoiceLanguage.Detect;

    /// <summary>
    /// The route for a note: the pinned language when the setting pins one; otherwise the detected one. Detection that
    /// answered nothing, or a language outside the two candidates (it cannot, being restricted, but a future Whisper
    /// might), reads as English, the language most notes are in.
    /// </summary>
    public static VoiceRoute For(VoiceLanguage setting, Maybe<string> detected) => setting switch
    {
        VoiceLanguage.English => new VoiceRoute(VoiceEngine.Whisper, English),
        VoiceLanguage.Georgian => new VoiceRoute(VoiceEngine.Whisper, Georgian),
        _ => new VoiceRoute(VoiceEngine.Whisper,
            detected.Map(code => code.Trim().ToLowerInvariant()).Where(code => code == Georgian).GetValueOrDefault(English)),
    };

    /// <summary>The setting's word for the `voice-language` command and Manage: detect, english or georgian.</summary>
    public static string WordFor(VoiceLanguage setting) => setting.ToString().ToLowerInvariant();

    /// <summary>The setting a word names (any case), or none for anything else.</summary>
    public static Maybe<VoiceLanguage> FromWord(string word) => (word ?? "").Trim().ToLowerInvariant() switch
    {
        "detect" or "auto" => VoiceLanguage.Detect,
        "english" or "en" => VoiceLanguage.English,
        "georgian" or "ka" => VoiceLanguage.Georgian,
        _ => Maybe<VoiceLanguage>.None,
    };
}
