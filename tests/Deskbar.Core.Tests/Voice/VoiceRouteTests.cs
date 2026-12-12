using CSharpFunctionalExtensions;
using Deskbar.Core.Voice;

namespace Deskbar.Core.Tests.Voice;

// Where a voice note's words come from (VoiceRoute; docs/superpowers/specs/2026-12-12-voice-notes-design.md, "Where the
// words come from"). Whisper's route (the two-argument For): a pinned language is used as it is and skips detection,
// Detect takes what detection answered between English and Georgian, and anything else reads as English. The Gemini
// route (pull request 2, the three-argument For) lays Manage's Gemini setting over it, with the fallback to Whisper.
public class VoiceRouteTests
{
    [Fact]
    public void Only_detect_needs_a_detection_pass()
    {
        Assert.True(VoiceRoute.NeedsDetection(VoiceLanguage.Detect));
        Assert.False(VoiceRoute.NeedsDetection(VoiceLanguage.English));
        Assert.False(VoiceRoute.NeedsDetection(VoiceLanguage.Georgian));
    }

    [Theory]
    [InlineData(VoiceLanguage.English, "ka", "en")]
    [InlineData(VoiceLanguage.Georgian, "en", "ka")]
    [InlineData(VoiceLanguage.Detect, "ka", "ka")]
    [InlineData(VoiceLanguage.Detect, "KA ", "ka")]
    [InlineData(VoiceLanguage.Detect, "en", "en")]
    [InlineData(VoiceLanguage.Detect, "de", "en")]
    public void The_route_is_whisper_with_the_pinned_or_detected_language(VoiceLanguage setting, string detected, string language)
    {
        Assert.Equal(new VoiceRoute(VoiceEngine.Whisper, language), VoiceRoute.For(setting, detected));
    }

    [Fact]
    public void Detection_that_answered_nothing_reads_as_english()
    {
        Assert.Equal(VoiceRoute.English, VoiceRoute.For(VoiceLanguage.Detect, Maybe<string>.None).Language);
    }

    [Fact]
    public void Detection_chooses_between_english_and_georgian_only()
    {
        Assert.Equal(["en", "ka"], VoiceRoute.Candidates);
    }

    [Theory]
    [InlineData("detect", VoiceLanguage.Detect)]
    [InlineData("Auto", VoiceLanguage.Detect)]
    [InlineData("ENGLISH", VoiceLanguage.English)]
    [InlineData("en", VoiceLanguage.English)]
    [InlineData(" georgian ", VoiceLanguage.Georgian)]
    [InlineData("ka", VoiceLanguage.Georgian)]
    public void Words_name_the_settings(string word, VoiceLanguage setting)
    {
        Assert.Equal(setting, VoiceRoute.FromWord(word).Value);
    }

    [Fact]
    public void Other_words_name_nothing_and_each_setting_has_its_word()
    {
        Assert.True(VoiceRoute.FromWord("french").HasNoValue);
        Assert.Equal("detect", VoiceRoute.WordFor(VoiceLanguage.Detect));
        Assert.Equal("english", VoiceRoute.WordFor(VoiceLanguage.English));
        Assert.Equal("georgian", VoiceRoute.WordFor(VoiceLanguage.Georgian));
    }

    // --- the Gemini route --------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(VoiceLanguage.Detect, VoiceGemini.GeorgianOnly, true)]
    [InlineData(VoiceLanguage.Detect, VoiceGemini.Never, true)]
    [InlineData(VoiceLanguage.Detect, VoiceGemini.Always, false)]
    [InlineData(VoiceLanguage.English, VoiceGemini.GeorgianOnly, false)]
    [InlineData(VoiceLanguage.Georgian, VoiceGemini.GeorgianOnly, false)]
    [InlineData(VoiceLanguage.Georgian, VoiceGemini.Always, false)]
    public void Every_note_to_gemini_or_a_pinned_language_skips_detection(VoiceLanguage language, VoiceGemini gemini, bool detects)
    {
        Assert.Equal(detects, VoiceRoute.NeedsDetection(language, gemini));
    }

    [Theory]
    // Georgian only (the default): Georgian, pinned or detected, goes to Gemini; English and no answer stay with Whisper.
    [InlineData(VoiceLanguage.Detect, "ka", VoiceGemini.GeorgianOnly, VoiceEngine.Gemini, "ka")]
    [InlineData(VoiceLanguage.Detect, "en", VoiceGemini.GeorgianOnly, VoiceEngine.Whisper, "en")]
    [InlineData(VoiceLanguage.Detect, null, VoiceGemini.GeorgianOnly, VoiceEngine.Whisper, "en")]
    [InlineData(VoiceLanguage.English, null, VoiceGemini.GeorgianOnly, VoiceEngine.Whisper, "en")]
    [InlineData(VoiceLanguage.Georgian, null, VoiceGemini.GeorgianOnly, VoiceEngine.Gemini, "ka")]
    // Every note: Gemini, with the pinned language known, or left for Gemini to hear.
    [InlineData(VoiceLanguage.Detect, null, VoiceGemini.Always, VoiceEngine.Gemini, VoiceRoute.Spoken)]
    [InlineData(VoiceLanguage.English, null, VoiceGemini.Always, VoiceEngine.Gemini, "en")]
    [InlineData(VoiceLanguage.Georgian, null, VoiceGemini.Always, VoiceEngine.Gemini, "ka")]
    // Never: Whisper's route, Georgian pinned to "ka".
    [InlineData(VoiceLanguage.Detect, "ka", VoiceGemini.Never, VoiceEngine.Whisper, "ka")]
    [InlineData(VoiceLanguage.Georgian, null, VoiceGemini.Never, VoiceEngine.Whisper, "ka")]
    [InlineData(VoiceLanguage.English, null, VoiceGemini.Never, VoiceEngine.Whisper, "en")]
    public void The_gemini_setting_decides_which_notes_go_to_gemini(VoiceLanguage language, string? detected, VoiceGemini gemini, VoiceEngine engine, string code)
    {
        Assert.Equal(new VoiceRoute(engine, code), VoiceRoute.For(language, Maybe.From(detected!), gemini));
    }

    [Theory]
    [InlineData(VoiceLanguage.Detect, VoiceGemini.Always, true)]
    [InlineData(VoiceLanguage.Detect, VoiceGemini.GeorgianOnly, false)]
    [InlineData(VoiceLanguage.Georgian, VoiceGemini.Always, false)]
    [InlineData(VoiceLanguage.Georgian, VoiceGemini.GeorgianOnly, false)]
    public void The_fallback_detects_only_when_gemini_was_to_hear_the_language(VoiceLanguage language, VoiceGemini gemini, bool detects)
    {
        Assert.Equal(detects, VoiceRoute.FallbackNeedsDetection(language, gemini));
    }

    [Fact]
    public void A_georgian_note_falls_back_to_whisper_pinned_to_georgian()
    {
        // The route Gemini was on, then Whisper's route for the same note: what NoteWriter falls back to.
        Assert.Equal(VoiceEngine.Gemini, VoiceRoute.For(VoiceLanguage.Detect, "ka", VoiceGemini.GeorgianOnly).Engine);
        Assert.Equal(new VoiceRoute(VoiceEngine.Whisper, "ka"), VoiceRoute.For(VoiceLanguage.Detect, "ka"));
    }

    [Fact]
    public void The_line_says_why_whisper_wrote_it_down()
    {
        Assert.Equal("Gemini CLI not found, so Whisper wrote this down.",
            VoiceRoute.WhyWhisper(new GeminiProblem(GeminiFailure.NotFound, "x"), notFoundShown: false).Value);
        Assert.Equal("Gemini did not answer in time (no answer within 34 s), so Whisper wrote this down.",
            VoiceRoute.WhyWhisper(new GeminiProblem(GeminiFailure.TimedOut, "no answer within 34 s"), notFoundShown: false).Value);
        Assert.Equal("Gemini answered with more than the words, so Whisper wrote this down.",
            VoiceRoute.WhyWhisper(new GeminiProblem(GeminiFailure.Wordy, "90 words for a 5 s note"), notFoundShown: false).Value);
        Assert.Equal("Gemini failed (Please sign in again), so Whisper wrote this down.",
            VoiceRoute.WhyWhisper(new GeminiProblem(GeminiFailure.Failed, "Please sign in again.\n  at stack"), notFoundShown: false).Value);
    }

    [Fact]
    public void A_missing_cli_is_told_once_and_failures_every_time()
    {
        Assert.True(VoiceRoute.WhyWhisper(new GeminiProblem(GeminiFailure.NotFound, "x"), notFoundShown: true).HasNoValue);
        Assert.True(VoiceRoute.WhyWhisper(new GeminiProblem(GeminiFailure.Failed, "x"), notFoundShown: true).HasValue);
        Assert.True(VoiceRoute.WhyWhisper(new GeminiProblem(GeminiFailure.TimedOut, "x"), notFoundShown: true).HasValue);
        Assert.True(VoiceRoute.WhyWhisper(new GeminiProblem(GeminiFailure.Wordy, "x"), notFoundShown: true).HasValue);
    }

    [Fact]
    public void A_long_failure_is_cut_and_a_cancelled_call_has_no_line()
    {
        var line = VoiceRoute.WhyWhisper(new GeminiProblem(GeminiFailure.Failed, new string('x', 300)), notFoundShown: false).Value;

        Assert.True(line.Length < 160);
        Assert.True(VoiceRoute.WhyWhisper(new GeminiProblem(GeminiFailure.Cancelled, "Esc"), notFoundShown: false).HasNoValue);
    }

    [Theory]
    [InlineData("georgian", VoiceGemini.GeorgianOnly)]
    [InlineData(" Georgian-Only ", VoiceGemini.GeorgianOnly)]
    [InlineData("ALWAYS", VoiceGemini.Always)]
    [InlineData("every", VoiceGemini.Always)]
    [InlineData("never", VoiceGemini.Never)]
    [InlineData("off", VoiceGemini.Never)]
    public void Words_name_the_gemini_settings(string word, VoiceGemini setting)
    {
        Assert.Equal(setting, VoiceRoute.GeminiFromWord(word).Value);
    }

    [Fact]
    public void Each_gemini_setting_has_its_word_and_others_name_nothing()
    {
        Assert.True(VoiceRoute.GeminiFromWord("sometimes").HasNoValue);
        Assert.Equal("georgian", VoiceRoute.WordFor(VoiceGemini.GeorgianOnly));
        Assert.Equal("always", VoiceRoute.WordFor(VoiceGemini.Always));
        Assert.Equal("never", VoiceRoute.WordFor(VoiceGemini.Never));
    }
}
