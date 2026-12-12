using CSharpFunctionalExtensions;
using Deskbar.Core.Voice;

namespace Deskbar.Core.Tests.Voice;

// Where a voice note's words come from (VoiceRoute; docs/superpowers/specs/2026-12-12-voice-notes-design.md, "Where the
// words come from"). Pull request 1 has Whisper alone: a pinned language is used as it is and skips detection, Detect
// takes what detection answered between English and Georgian, and anything else reads as English.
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
}
