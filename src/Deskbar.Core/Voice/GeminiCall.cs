namespace Deskbar.Core.Voice;

// THE GEMINI CLI CALL THAT WRITES A NOTE DOWN, as measured on the owner's PC (Gemini CLI 0.46.0, signed in with
// oauth-personal). Design: docs/superpowers/specs/2026-12-12-voice-notes-design.md, "Where the words come from".
//
//     GEMINI_CLI_TRUST_WORKSPACE=true gemini -m flash-lite -e none --approval-mode plan -o json -p "Transcribe ... @note.wav ..."
//
// run in a fresh temp folder holding only the WAV (Deskbar.Windows' GeminiEngine makes and removes it):
//
//   -m flash-lite            7 s end to end for an 8 s note (3.3 s at Google, the rest the CLI starting); the default
//                            model thinks first and took 19 s.
//   -e none                  no extensions load, so nothing the user installed for coding runs here.
//   --approval-mode plan     read-only: the CLI may read @note.wav and nothing it does can write or run anything.
//   -o json                  one JSON object on stdout, read by GeminiReply.
//   -p "..."                 the prompt; `@note.wav` makes the CLI attach the file beside it.
//   GEMINI_CLI_TRUST_WORKSPACE=true   the documented headless switch: without it the CLI asks whether to trust the
//                            folder, a question nobody is there to answer.
//   NO_BROWSER=true          an expired sign-in fails fast rather than opening a browser and waiting (unmeasured).
//
// Deskbar runs Google's own CLI and nothing else: it never reads the CLI's tokens or its settings, and the recording
// goes to Google under the user's own Google sign-in (Manage's Voice notes section says so beside the setting). Pure
// data, so a test pins the call and a change to it is a visible diff.
public static class GeminiCall
{
    /// <summary>The recording's name in the call's folder; the prompt names it after an @ so the CLI attaches it.</summary>
    public const string FileName = "note.wav";

    /// <summary>The prompt. Measured 12-12 with flash-lite: naming Georgian in it ("Georgian in Georgian script") made an
    /// English note come back as numbered reasoning about the conflict before the transcript, so it names no language;
    /// this wording gave the bare transcript on two runs out of two. "No comments" keeps the reply to the words alone.</summary>
    public const string Prompt =
        "Transcribe the speech in @" + FileName + " verbatim, in the language it is spoken in. "
        + "Reply with the transcript only, no comments.";

    /// <summary>The environment variable that trusts the call's folder without a question, and its value.</summary>
    public const string TrustVariable = "GEMINI_CLI_TRUST_WORKSPACE";

    public const string TrustValue = "true";

    /// <summary>
    /// Set so an expired or missing sign-in fails at once instead of the CLI opening a browser for the Google sign-in and
    /// waiting on it until the timeout (the CLI's documented switch for machines without a browser). NOT MEASURED: no
    /// expired sign-in has been tried on the owner's PC; VN24 in the manual test script covers it.
    /// </summary>
    public const string NoBrowserVariable = "NO_BROWSER";

    public const string NoBrowserValue = "true";

    /// <summary>
    /// How long a call on a note of <paramref name="duration"/> may take before it is ended and Whisper writes the note down
    /// instead: 30 s for the CLI to start and the round trip, plus half the note's length for the upload and the
    /// transcription, so a 5-minute note gets 3 minutes where a short one is still let go after about half a minute. The
    /// measured case, an 8 s note, took 7 s.
    /// </summary>
    public static TimeSpan TimeoutFor(TimeSpan duration) =>
        TimeSpan.FromSeconds(30) + TimeSpan.FromTicks(Math.Max(0, duration.Ticks) / 2);

    /// <summary>The CLI's arguments, one by one (CommandLineQuoting quotes them for cmd and the C runtime).</summary>
    public static IReadOnlyList<string> Arguments { get; } =
        ["-m", "flash-lite", "-e", "none", "--approval-mode", "plan", "-o", "json", "-p", Prompt];
}
