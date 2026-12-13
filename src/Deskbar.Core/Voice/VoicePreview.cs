using CSharpFunctionalExtensions;

namespace Deskbar.Core.Voice;

// THE LIVE WORDS UNDER A LISTENING BOX (Deskbar task b735ed8c, "can you show what's being said so that i know it's
// understanding me well?"). Petre picked "Live Whisper line, every note" from the mockup
// (https://claude.ai/artifact/QAtx9nckRX9vjrvxAqFeFb):
//
//   - While the microphone listens, Whisper on this PC reads the recording so far about every two seconds (Every), one
//     pass at a time (the next waits for the last to finish), and the line under the box shows what it heard, dim and
//     italic, because it is a draft.
//   - Only the last 30 s are read (Tail): Whisper works in 30 s windows (a shorter clip is padded to one), so a pass costs
//     the same at minute four as at second five, about 1.7 s on the owner's 14900K.
//   - When the recording stops the draft goes, and the final pass writes the words into the box as before, by the note's
//     own route (VoiceRoute: Gemini for Georgian). The live line is always Whisper, so for a Georgian note it is rough
//     (Whisper's Georgian is weak), which Petre accepted: it is there to show that the microphone hears you.
//   - The language: a pinned one is used as is. Left to detection, Whisper's own restricted detection (English or
//     Georgian, as the final pass does) runs once, on the first pass with at least DetectFrom of speech, and its answer
//     holds for the rest of the note's drafts. Before then nothing is shown, so a Georgian speaker never first sees an
//     English guess at their words.
//   - Silence is not read: a tail whose loudest sample is under Speech (about -34 dBFS) is skipped. Whisper "hears"
//     words in silence, and a draft of words nobody said would undo the point of the line. Not the recorder's Silence
//     floor (-50 dBFS), which only tells a dead input: a quiet room's noise is above that (review of the first draft).
//   - A pass still running when the note stops is cancelled. A transcription stops when whisper.cpp next checks the
//     token; a detection (once per note, around the third second) runs to its end, so in that one case the final pass
//     can start up to one encoder pass late (about a second on the 14900K). Work still waiting at the gate is dropped.
//
// Pure, so the tests settle it; VoiceNote (in the App) runs the passes.
public static class VoicePreview
{
    /// <summary>How long after one draft the next pass starts.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(2);

    /// <summary>How much of the end of the recording a pass reads: one Whisper window.</summary>
    public static readonly TimeSpan Tail = TimeSpan.FromSeconds(30);

    /// <summary>Less than this recorded and there is nothing worth a pass.</summary>
    public static readonly TimeSpan Shortest = TimeSpan.FromSeconds(1);

    /// <summary>With the language left to detection, the first pass waits for this much, so the detection has speech to go on.</summary>
    public static readonly TimeSpan DetectFrom = TimeSpan.FromSeconds(3);

    /// <summary>The loudest sample a tail needs before it is read: speech, not a quiet room (see the header).</summary>
    public const float Speech = 0.02f;

    /// <summary>The most characters the line shows: the end of the draft, after an ellipsis, so it stays a few lines tall.</summary>
    public const int Longest = 240;

    /// <summary>The language a pinned setting gives the drafts, in Whisper's code; none when it is left to detection.</summary>
    public static Maybe<string> Pinned(VoiceLanguage setting) => setting switch
    {
        VoiceLanguage.English => VoiceRoute.English,
        VoiceLanguage.Georgian => VoiceRoute.Georgian,
        _ => Maybe<string>.None,
    };

    /// <summary>The drafts' language from a detection's answer, read the way the final pass reads it (VoiceRoute.For).</summary>
    public static string Detected(Maybe<string> detected) => VoiceRoute.For(VoiceLanguage.Detect, detected).Language;

    /// <summary>
    /// Whether a pass is worth running on <paramref name="heard"/> of recording whose loudest sample is
    /// <paramref name="peak"/>: long enough (and long enough to detect from, while the language is unknown), and loud
    /// enough to hold speech (<see cref="Speech"/>).
    /// </summary>
    public static bool Worth(TimeSpan heard, float peak, bool languageKnown) =>
        heard >= (languageKnown ? Shortest : DetectFrom) && peak >= Speech;

    /// <summary>The draft as the line shows it: trimmed, and only its end past <see cref="Longest"/> characters, from a word's start.</summary>
    public static string Shown(string draft)
    {
        var text = (draft ?? "").Trim();
        if (text.Length <= Longest) return text;
        var end = text[^Longest..];
        var space = end.IndexOf(' ');
        return "…" + (space is > 0 and < 40 ? end[(space + 1)..] : end);
    }
}
