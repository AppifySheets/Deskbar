using System.Text.RegularExpressions;

namespace Deskbar.Core.Voice;

/// <summary>The box's text after words were put in, and where the caret goes (right after them).</summary>
public sealed record Inserted(string Text, int Caret);

// THE WORDS OF A VOICE NOTE, from Whisper's segments to the text put in a box. Design:
// docs/superpowers/specs/2026-12-12-voice-notes-design.md, "What the user sees", step 3: "The words are inserted at the
// caret, as plain editable text."
//
// Clean: whisper.cpp marks silence and noise with bracketed tokens of its own ("[BLANK_AUDIO]", "[ Silence ]",
// "(music)") and starts each segment with a space. Those markers are not words anyone said, so a segment that is only a
// marker is dropped, the segments are joined with single spaces, and runs of white space fold to one. Nothing else is
// changed: Whisper's casing and punctuation are the point of using the small model.
//
// InsertAt: the words go where the caret is. A space goes in front when the caret follows a character that is not white
// space (so "fix the" + "login page" reads "fix the login page"), and one after when the caret sits right before a word.
// Pure, so the tests settle it.
public static class VoiceText
{
    // A segment that is nothing but one bracketed or parenthesised marker, such as "[BLANK_AUDIO]" or " (silence) ".
    static readonly Regex Marker = new(@"^\s*(\[[^\]]*\]|\([^)]*\))\s*$", RegexOptions.Compiled);

    // A marker standing inside a segment among real words; whisper.cpp writes [BLANK_AUDIO] that way at a note's end.
    static readonly Regex BlankAudio = new(@"\[\s*BLANK_AUDIO\s*\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);

    /// <summary>Whisper's segments as one line of words, its silence and noise markers left out (see the header).</summary>
    public static string Clean(IEnumerable<string> segments) =>
        Spaces.Replace(
            string.Join(" ", segments.Where(s => !Marker.IsMatch(s ?? "")).Select(s => BlankAudio.Replace(s ?? "", " "))),
            " ").Trim();

    /// <summary>
    /// <paramref name="words"/> put into <paramref name="text"/> at <paramref name="caret"/> (clamped to the text), with a
    /// space before them when the caret follows a non-space and one after when a non-space follows; the caret lands right
    /// after the words. Words that are empty change nothing.
    /// </summary>
    public static Inserted InsertAt(string text, int caret, string words)
    {
        var current = text ?? "";
        var at = Math.Clamp(caret, 0, current.Length);
        var said = (words ?? "").Trim();
        if (said.Length == 0) return new Inserted(current, at);
        var before = at > 0 && !char.IsWhiteSpace(current[at - 1]) ? " " : "";
        var after = at < current.Length && !char.IsWhiteSpace(current[at]) ? " " : "";
        var put = before + said + after;
        return new Inserted(current.Insert(at, put), at + before.Length + said.Length);
    }
}
