using System.Diagnostics;
using CSharpFunctionalExtensions;
using Deskbar.Core.Voice;
using Deskbar.Windows.Voice;

namespace Deskbar.App.Voice;

// A NOTE'S SAMPLES TO WORDS, by the route VoiceRoute (Core) decides. Design: docs/superpowers/specs/2026-12-12-voice-notes-design.md,
// "Where the words come from"; pull request 2 added Gemini, and this file with it, so the routing lives apart from the
// box (VoiceNote) and the shared pieces (VoiceNotes).
//
//   1. Detection, when the settings ask for it (VoiceRoute.NeedsDetection with both settings): Whisper's own, between
//      English and Georgian. Every note going to Gemini skips it, and so does a pinned language.
//   2. The route (VoiceRoute.For): Whisper with the language, or Gemini.
//   3. Gemini: the recording goes to Google's Gemini CLI (GeminiEngine), and the box's line says "Gemini is writing it
//      down…" (the progress report), since it takes about 7 s where Whisper takes about 2.
//   4. THE FALLBACK. Gemini not found, failing, answering with more than the words, or past its timeout (30 s plus half
//      the note's length, GeminiCall.TimeoutFor): Whisper writes the note down after all, with Whisper's route
//      (detecting the language first if Gemini was to hear it itself), and the words come with a line saying why
//      (VoiceRoute.WhyWhisper). A missing CLI says so once per run (Manage says it too); the rest say so every time.
//      Thrown away (Esc, the caller's token): nothing follows, the note is gone.
//
// Each step is traced (ClickTrace, behind the one trace switch): the route and, for Gemini, how long it took and how it
// ended, so "why did Whisper write my Georgian note" has an answer in the log.
static class NoteWriter
{
    /// <summary>Manage's Gemini setting, read when a note is turned into words (the App wires it to WorkspaceManager.State).</summary>
    internal static Func<VoiceGemini> Gemini { get; set; } = () => VoiceGemini.GeorgianOnly;

    // Set (1) once a note's line has said the Gemini CLI was not found, so later notes in this run do not repeat it
    // (VoiceRoute.WhyWhisper). An int for Interlocked: notes are written down off the UI thread.
    static int notFoundShown;

    /// <summary>
    /// A note's words by its route, with the line to show beside them when Whisper stood in for Gemini.
    /// <paramref name="engine"/> hears which engine is writing the note down as that changes (Gemini, then Whisper on a
    /// fallback), for the box's line.
    /// </summary>
    internal static async Task<Result<VoiceWords>> Words(Captured captured, VoiceLanguage language, IProgress<VoiceEngine> engine, CancellationToken cancel)
    {
        var gemini = Gemini();
        var whisper = VoiceNotes.Whisper;
        var detected = VoiceRoute.NeedsDetection(language, gemini)
            ? await whisper.Detect(captured.Samples, cancel)
            : Result.Success(Maybe<string>.None);
        if (detected.IsFailure) return Result.Failure<VoiceWords>(detected.Error);
        var route = VoiceRoute.For(language, detected.Value, gemini);
        ClickTrace.Write($"voice: {captured.Duration.TotalSeconds:0.0} s note, {route.Engine} with language {route.Language}"
                         + (VoiceRoute.NeedsDetection(language, gemini) ? $" (detected {detected.Value.GetValueOrDefault("nothing")})" : " (not detected)")
                         + $", Gemini setting {gemini}");
        if (route.Engine == VoiceEngine.Whisper)
            return (await whisper.Transcribe(captured.Samples, route.Language, cancel)).Map(text => new VoiceWords(text, Maybe<string>.None));

        engine.Report(VoiceEngine.Gemini);
        var clock = Stopwatch.StartNew();
        var heard = await GeminiEngine.Transcribe(VoiceNotes.TempDir, captured.WriteWav, captured.Duration, GeminiCall.TimeoutFor(captured.Duration), cancel);
        ClickTrace.Write($"voice: Gemini took {clock.Elapsed.TotalSeconds:0.0} s, "
                         + (heard.IsSuccess ? $"{heard.Value.Length} characters" : $"{heard.Error.Kind}: {heard.Error.Detail}"));
        if (heard.IsSuccess) return new VoiceWords(heard.Value, Maybe<string>.None);
        if (heard.Error.Kind == GeminiFailure.Cancelled) return Result.Failure<VoiceWords>("Cancelled.");
        return await Fallback(captured, language, gemini, detected.Value, heard.Error, engine, cancel);
    }

    // Whisper writes the note down after all (THE FALLBACK in the header), with the line that says why.
    static async Task<Result<VoiceWords>> Fallback(Captured captured, VoiceLanguage language, VoiceGemini gemini, Maybe<string> detected,
        GeminiProblem why, IProgress<VoiceEngine> engine, CancellationToken cancel)
    {
        engine.Report(VoiceEngine.Whisper);
        var whisper = VoiceNotes.Whisper;
        var known = VoiceRoute.FallbackNeedsDetection(language, gemini)
            ? await whisper.Detect(captured.Samples, cancel)
            : Result.Success(detected);
        if (known.IsFailure) return Result.Failure<VoiceWords>(known.Error);
        var route = VoiceRoute.For(language, known.Value);
        ClickTrace.Write($"voice: Whisper stands in for Gemini, language {route.Language}");
        return (await whisper.Transcribe(captured.Samples, route.Language, cancel)).Map(text => new VoiceWords(text, Why(why)));
    }

    // The line for this fallback; a missing CLI's line only the first time in this run (the flag flips once).
    static Maybe<string> Why(GeminiProblem problem) =>
        VoiceRoute.WhyWhisper(problem, problem.Kind == GeminiFailure.NotFound && Interlocked.Exchange(ref notFoundShown, 1) == 1);
}
