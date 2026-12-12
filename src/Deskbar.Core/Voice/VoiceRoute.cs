using CSharpFunctionalExtensions;

namespace Deskbar.Core.Voice;

// WHERE A VOICE NOTE'S WORDS COME FROM. Design: docs/superpowers/specs/2026-12-12-voice-notes-design.md, "Where the
// words come from".
//
// Manage's Language setting (AppState.VoiceLanguage) either pins the language or leaves it to detection. Detection is
// Whisper's own, restricted to the two languages the owner speaks (DetectLanguageWithProbability with "en" and "ka"),
// and it costs a pass about as long as the transcription itself, which is why pinning the language skips it.
//
// THE ENGINE. Whisper, on this PC, or Gemini (through Google's own CLI, on the owner's subscription), chosen here from
// Manage's Gemini setting (AppState.VoiceGemini), so the boxes and the recorder never learn about it:
//
//   Gemini setting   Language    detection   route
//   GeorgianOnly     Detect      yes         Georgian: Gemini ("ka"); English or no answer: Whisper "en"
//   GeorgianOnly     English     no          Whisper "en"
//   GeorgianOnly     Georgian    no          Gemini ("ka")
//   Always           any         no          Gemini (the pinned language, or Spoken when left to detection)
//   Never            any         as before   Whisper with the pinned or detected language (Whisper's route)
//
// THE FALLBACK. When Gemini is not found, fails or times out, the note goes to Whisper's route after all: the
// two-argument For, the one Whisper alone would have taken. If detection was skipped only because Gemini was going to
// hear the language itself (Always with Detect), it runs then (FallbackNeedsDetection). The line under the box says why,
// in a sentence (WhyWhisper; a missing CLI only once per run). A cancelled call (Esc) has no fallback: the note is thrown
// away.
//
// Pure, so the tests settle the table.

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

/// <summary>
/// Manage's Gemini setting for voice notes (AppState.VoiceGemini): which notes go to Google's Gemini CLI. Stored by name
/// in state.json; the first member is the default, so a state.json without the key loads as GeorgianOnly.
/// </summary>
public enum VoiceGemini
{
    /// <summary>Notes in Georgian (pinned or detected) go to Gemini, English ones stay with Whisper (the default).</summary>
    GeorgianOnly,

    /// <summary>Every note goes to Gemini, with no detection pass.</summary>
    Always,

    /// <summary>No note goes to Gemini: Whisper writes everything down, Georgian pinned to "ka".</summary>
    Never,
}

/// <summary>Which engine makes a note's words: Whisper on this PC, or Gemini through Google's CLI.</summary>
public enum VoiceEngine
{
    Whisper,
    Gemini,
}

/// <summary>A note's words, and the line to show under the box with them (why Whisper wrote down a note meant for Gemini).</summary>
public sealed record VoiceWords(string Text, Maybe<string> Note);

/// <summary>
/// The route a note takes: the engine, and the language code that engine is told (Whisper's "en" or "ka"). For Gemini the
/// language is the one known before the call, which Gemini itself is not told (it hears it), or <see cref="Spoken"/>.
/// </summary>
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

    // --- the Gemini route (pull request 2; the table in the header) ----------------------------------------------------

    /// <summary>The language of a Gemini route sent off with no detection (Always with Detect): Gemini hears it itself.</summary>
    public const string Spoken = "auto";

    /// <summary>
    /// Whether a detection pass runs before the words are made, given both settings. Every note going to Gemini needs none:
    /// Gemini hears the language. Otherwise only Detect needs one.
    /// </summary>
    public static bool NeedsDetection(VoiceLanguage setting, VoiceGemini gemini) =>
        gemini != VoiceGemini.Always && NeedsDetection(setting);

    /// <summary>
    /// The route for a note with both settings: Whisper's route (the two-argument For) unless the Gemini setting sends this
    /// note to Gemini, which Always does for every note and GeorgianOnly for a Georgian one.
    /// </summary>
    public static VoiceRoute For(VoiceLanguage setting, Maybe<string> detected, VoiceGemini gemini) =>
        (gemini, whisper: For(setting, detected)) switch
        {
            (VoiceGemini.Always, _) when setting == VoiceLanguage.Detect && detected.HasNoValue => new VoiceRoute(VoiceEngine.Gemini, Spoken),
            (VoiceGemini.Always, var whisper) => whisper with { Engine = VoiceEngine.Gemini },
            (VoiceGemini.GeorgianOnly, { Language: Georgian } whisper) => whisper with { Engine = VoiceEngine.Gemini },
            (_, var whisper) => whisper,
        };

    /// <summary>
    /// Whether falling back to Whisper needs the detection pass that was skipped because Gemini was to hear the language
    /// (Always with Detect). The fallback's route is then the two-argument For with what that pass answers.
    /// </summary>
    public static bool FallbackNeedsDetection(VoiceLanguage setting, VoiceGemini gemini) =>
        NeedsDetection(setting) && !NeedsDetection(setting, gemini);

    /// <summary>
    /// The line under the box when Whisper wrote down a note meant for Gemini, or none. None for a cancelled call (the note
    /// is thrown away, nothing is written down), and none for a missing CLI once the line has been shown in this run
    /// (<paramref name="notFoundShown"/>): without the CLI every Georgian note would otherwise carry the same news, which
    /// Manage's Voice notes section already gives. A failure or a timeout is told every time, since each is about that note.
    /// A failure's own detail is cut to a readable length.
    /// </summary>
    public static Maybe<string> WhyWhisper(GeminiProblem problem, bool notFoundShown) => problem.Kind switch
    {
        GeminiFailure.NotFound when notFoundShown => Maybe<string>.None,
        GeminiFailure.NotFound => "Gemini CLI not found, so Whisper wrote this down.",
        GeminiFailure.TimedOut => $"Gemini did not answer in time ({Shortened(problem.Detail)}), so Whisper wrote this down.",
        GeminiFailure.Wordy => "Gemini answered with more than the words, so Whisper wrote this down.",
        GeminiFailure.Failed => $"Gemini failed ({Shortened(problem.Detail)}), so Whisper wrote this down.",
        _ => Maybe<string>.None,
    };

    /// <summary>The Gemini setting's word for the `voice-gemini` command and Manage: georgian, always or never.</summary>
    public static string WordFor(VoiceGemini setting) => setting switch
    {
        VoiceGemini.Always => "always",
        VoiceGemini.Never => "never",
        _ => "georgian",
    };

    /// <summary>The Gemini setting a word names (any case), or none for anything else.</summary>
    public static Maybe<VoiceGemini> GeminiFromWord(string word) => (word ?? "").Trim().ToLowerInvariant() switch
    {
        "georgian" or "georgian-only" or "ka" => VoiceGemini.GeorgianOnly,
        "always" or "every" or "all" => VoiceGemini.Always,
        "never" or "off" => VoiceGemini.Never,
        _ => Maybe<VoiceGemini>.None,
    };

    // One line of the detail, at most 100 characters: the CLI's messages can run to a stack trace.
    static string Shortened(string detail)
    {
        var line = (detail ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? "no reason given";
        return (line.Length > 100 ? line[..99] + "…" : line).TrimEnd('.');
    }
}
