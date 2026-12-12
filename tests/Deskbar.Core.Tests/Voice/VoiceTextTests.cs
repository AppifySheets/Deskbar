using Deskbar.Core.Voice;

namespace Deskbar.Core.Tests.Voice;

// A voice note's words, from Whisper's segments to the box (VoiceText; docs/superpowers/specs/2026-12-12-voice-notes-design.md,
// "What the user sees", step 3). Clean drops whisper.cpp's silence and noise markers; InsertAt puts the words at the caret
// with a space where a word would otherwise run into them.
public class VoiceTextTests
{
    [Fact]
    public void Clean_joins_segments_and_folds_white_space()
    {
        Assert.Equal("Fix the login page. Then deploy.", VoiceText.Clean([" Fix the login", "  page.", "\n Then deploy. "]));
    }

    [Fact]
    public void Clean_drops_marker_segments_and_blank_audio()
    {
        Assert.Equal("Hello there.", VoiceText.Clean(["[BLANK_AUDIO]", " Hello there. [BLANK_AUDIO]", " (silence)", "[ Music ]"]));
    }

    [Fact]
    public void Clean_of_nothing_said_is_empty()
    {
        Assert.Equal("", VoiceText.Clean(["[BLANK_AUDIO]"]));
        Assert.Equal("", VoiceText.Clean([]));
    }

    [Fact]
    public void Words_go_in_an_empty_box_as_they_are()
    {
        Assert.Equal(new Inserted("Fix it", 6), VoiceText.InsertAt("", 0, " Fix it "));
    }

    [Fact]
    public void A_space_goes_before_words_that_follow_a_word()
    {
        Assert.Equal(new Inserted("fix the login page", 18), VoiceText.InsertAt("fix the", 7, "login page"));
    }

    [Fact]
    public void No_space_after_a_space_and_one_before_a_following_word()
    {
        Assert.Equal(new Inserted("fix the login page now", 18), VoiceText.InsertAt("fix the now", 8, "login page"));
    }

    [Fact]
    public void A_caret_past_the_end_is_the_end_and_empty_words_change_nothing()
    {
        Assert.Equal(new Inserted("a b", 3), VoiceText.InsertAt("a", 99, "b"));
        Assert.Equal(new Inserted("abc", 1), VoiceText.InsertAt("abc", 1, "  "));
    }
}
