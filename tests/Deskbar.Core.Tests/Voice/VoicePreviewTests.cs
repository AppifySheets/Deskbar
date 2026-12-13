using CSharpFunctionalExtensions;
using Deskbar.Core.Voice;

namespace Deskbar.Core.Tests.Voice;

// The live words under a listening box (VoicePreview, Deskbar task b735ed8c): which language the drafts are made in,
// when a pass is worth running, and how much of a long draft the line shows.
public class VoicePreviewTests
{
    [Theory]
    [InlineData(VoiceLanguage.English, "en")]
    [InlineData(VoiceLanguage.Georgian, "ka")]
    public void A_pinned_language_is_used_as_is(VoiceLanguage setting, string language) =>
        Assert.Equal(language, VoicePreview.Pinned(setting).Value);

    [Fact]
    public void Detect_leaves_the_language_to_a_detection() =>
        Assert.True(VoicePreview.Pinned(VoiceLanguage.Detect).HasNoValue);

    [Theory]
    [InlineData("ka", "ka")]
    [InlineData("en", "en")]
    [InlineData("de", "en")]
    public void A_detection_is_read_as_the_final_pass_reads_it(string detected, string language) =>
        Assert.Equal(language, VoicePreview.Detected(detected));

    [Fact]
    public void No_detection_answer_reads_as_english() =>
        Assert.Equal("en", VoicePreview.Detected(Maybe<string>.None));

    [Theory]
    [InlineData(0.5, true, false)]
    [InlineData(1.0, true, true)]
    [InlineData(2.0, false, false)]
    [InlineData(3.0, false, true)]
    public void A_pass_waits_for_enough_speech(double seconds, bool languageKnown, bool worth) =>
        Assert.Equal(worth, VoicePreview.Worth(TimeSpan.FromSeconds(seconds), 0.2f, languageKnown));

    [Fact]
    public void A_quiet_room_is_never_read() =>
        Assert.False(VoicePreview.Worth(TimeSpan.FromSeconds(10), 0.01f, languageKnown: true));

    [Fact]
    public void A_short_draft_is_shown_whole_and_trimmed() =>
        Assert.Equal("the bar should keep the strip", VoicePreview.Shown("  the bar should keep the strip "));

    [Fact]
    public void A_long_draft_shows_its_end_from_a_word_start()
    {
        var draft = string.Join(' ', Enumerable.Range(0, 100).Select(i => $"word{i}"));
        var shown = VoicePreview.Shown(draft);
        Assert.StartsWith("…word", shown);
        Assert.EndsWith("word99", shown);
        Assert.True(shown.Length <= VoicePreview.Longest + 1);
    }
}
