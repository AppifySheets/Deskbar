using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Voice;

// WHAT THE GEMINI CLI ANSWERED, read from its `-o json` output. Design: docs/superpowers/specs/2026-12-12-voice-notes-design.md,
// "Where the words come from" and "Pieces" (Voice/GeminiReply).
//
// The CLI prints one JSON object on stdout. A success, as measured on the owner's PC with Gemini CLI 0.46.0:
//
//     {"response":"Make the quick find remember the last search.","stats":{"models":{"gemini-3.1-flash-lite":{...}}}}
//
// and a failure carries an `error` object ({"error":{"type":"...","message":"...","code":...}}) in place of the response.
// Only stdout is parsed for the words: stderr carries the CLI's chatter ("Ripgrep is not available. Falling back to
// GrepTool.", "Loaded cached credentials."), which is no part of the answer. Stdout is read leniently all the same: a
// version that prints a line of its own before the JSON still parses, because the object is taken from the first line
// that starts with '{', and only the one JSON value there is read (a notice after it is ignored). Read then cleans the
// words (a code fence or quotes around them) and refuses a reply far longer than the note could hold.
//
// THE THREE WAYS IT FAILS, each a value rather than an exception (the box shows it and Whisper takes over): the text holds
// no JSON object, the object carries an `error`, or the response is missing or empty. Pure, so the tests settle it with
// real-shaped output.
public static class GeminiReply
{
    /// <summary>The transcript in the CLI's stdout (its `response` field, trimmed), or why there is none.</summary>
    public static Result<string> Parse(string stdout) =>
        Root(stdout).Bind(root =>
            ErrorOf(root) is { HasValue: true } error ? Result.Failure<string>(error.Value)
            : root.TryGetProperty("response", out var response) && response.ValueKind == JsonValueKind.String
              && response.GetString() is { } words && !string.IsNullOrWhiteSpace(words)
                ? Result.Success(words.Trim())
                : Result.Failure<string>("Gemini's reply held no words."));

    /// <summary>
    /// The message of an `error` object in <paramref name="text"/> (stdout or stderr of a call that failed), or none when
    /// the text holds no such object. The engine uses it to say why a call with a nonzero exit code failed.
    /// </summary>
    public static Maybe<string> ErrorIn(string text) =>
        Root(text).Map(ErrorOf).GetValueOrDefault(Maybe<string>.None);

    // The JSON object: exactly ONE JSON value read from the start of the first line that begins with '{' (leading blanks on
    // that line allowed), so a line of chatter before the object is skipped, and a notice the CLI prints AFTER the object
    // is never read (JsonDocument.ParseValue stops at the end of the first value; Utf8JsonReader does not look further).
    // The line is found by its offset as the lines are walked, never by searching the text for the line's content, which
    // could match earlier inside a chatter line. A chatter line with a brace in its middle does not begin with one, so it
    // is skipped. A value that is not an object fails. The JsonDocument is cloned out of its using, so nothing pooled is
    // kept alive.
    static Result<JsonElement> Root(string text)
    {
        var all = text ?? "";
        if (all.Trim().Length == 0) return Result.Failure<JsonElement>("Gemini printed nothing.");
        var start = FirstObjectLine(all);
        if (start < 0) return Result.Failure<JsonElement>("Gemini's reply was not JSON.");
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(all[start..]));
            using var document = JsonDocument.ParseValue(ref reader);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? Result.Success(document.RootElement.Clone())
                : Result.Failure<JsonElement>("Gemini's reply was not a JSON object.");
        }
        catch (JsonException)
        {
            return Result.Failure<JsonElement>("Gemini's reply was not JSON.");
        }
    }

    // The offset in `text` of the '{' that begins the first line starting with one (after its leading blanks), or -1. Each
    // line's offset is carried as the lines are walked: the line's length plus the '\n' that ended it.
    static int FirstObjectLine(string text) =>
        text.Split('\n').Aggregate(
            (Offset: 0, Found: -1),
            (state, line) => state.Found >= 0 ? state
                : line.TrimStart().StartsWith('{') ? (state.Offset, state.Offset + line.Length - line.TrimStart().Length)
                : (state.Offset + line.Length + 1, -1)).Found;

    // --- the words, cleaned and checked (pull request 2's review) ---------------------------------------------------------

    /// <summary>
    /// More words than this per second of audio cannot be speech: fast speech is about 3 words a second, so 6, plus a margin
    /// of <see cref="WordMargin"/> for a short note, leaves room for any real talker and catches a reply that explains
    /// itself, comments on the audio or answers the note instead of writing it down.
    /// </summary>
    public const double WordsPerSecond = 6;

    public const int WordMargin = 20;

    /// <summary>
    /// The words of a call on a note of <paramref name="duration"/>: the response (Parse), cleaned of a code fence or quotes
    /// around it (Clean), and refused as <see cref="GeminiFailure.Wordy"/> when it holds more words than speech of that
    /// length could (<see cref="WordsPerSecond"/>), so Whisper writes the note down instead of the box taking a lecture.
    /// </summary>
    public static Result<string, GeminiProblem> Read(string stdout, TimeSpan duration) =>
        Parse(stdout).Map(Clean).MapError(e => new GeminiProblem(GeminiFailure.Failed, e))
            .Bind(words => words.Length == 0
                ? Result.Failure<string, GeminiProblem>(new GeminiProblem(GeminiFailure.Failed, "Gemini's reply held no words."))
                : WordCount(words) > MostWords(duration)
                    ? Result.Failure<string, GeminiProblem>(new GeminiProblem(GeminiFailure.Wordy,
                        $"{WordCount(words)} words for a {duration.TotalSeconds:0} s note, at most {MostWords(duration):0} expected"))
                    : Result.Success<string, GeminiProblem>(words));

    /// <summary>The most words a note of <paramref name="duration"/> can hold (see <see cref="WordsPerSecond"/>).</summary>
    public static double MostWords(TimeSpan duration) => WordsPerSecond * Math.Max(0, duration.TotalSeconds) + WordMargin;

    /// <summary>
    /// The response without what a model wraps a transcript in: a Markdown code fence around the whole of it (with or
    /// without a language after the opening fence), then one pair of quotes around the whole of it (straight, curly, the
    /// low-high pair Georgian typesetting uses, or guillemets). Quotes inside the words are left alone.
    /// </summary>
    public static string Clean(string response) => Unquoted(Unfenced((response ?? "").Trim()).Trim()).Trim();

    static readonly Regex Fence = new(@"\A```[^\n]*\n(?<body>.*?)\n?```\z", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    static readonly IReadOnlyList<(string Open, string Close)> QuotePairs =
        [("\"", "\""), ("\u201C", "\u201D"), ("\u201E", "\u201C"), ("\u00AB", "\u00BB"), ("'", "'")];

    static string Unfenced(string text) => Fence.Match(text) is { Success: true } fenced ? fenced.Groups["body"].Value : text;

    static string Unquoted(string text) =>
        QuotePairs.FirstOrDefault(pair => text.Length >= pair.Open.Length + pair.Close.Length
                                          && text.StartsWith(pair.Open, StringComparison.Ordinal)
                                          && text.EndsWith(pair.Close, StringComparison.Ordinal)
                                          // "a" and "b" is not one quoted run: the inside must not close the pair itself.
                                          && !text[pair.Open.Length..^pair.Close.Length].Contains(pair.Close, StringComparison.Ordinal)) is ({ } open, { } close)
            ? text[open.Length..^close.Length]
            : text;

    static int WordCount(string words) => words.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    // An `error` that is an object: its message, else its type, else a plain "Gemini reported an error". An `error` that is
    // a bare string is taken as the message. A null or absent `error` is no error.
    static Maybe<string> ErrorOf(JsonElement root) =>
        !root.TryGetProperty("error", out var error) ? Maybe<string>.None
        : error.ValueKind == JsonValueKind.String && error.GetString() is { Length: > 0 } said ? Maybe.From(said.Trim())
        : error.ValueKind == JsonValueKind.Object
            ? Maybe.From(Text(error, "message").Or(Text(error, "type")).GetValueOrDefault("Gemini reported an error."))
            : Maybe<string>.None;

    static Maybe<string> Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { } text
        && !string.IsNullOrWhiteSpace(text)
            ? Maybe.From(text.Trim())
            : Maybe<string>.None;
}

/// <summary>Why a Gemini call gave no words. Every kind but <see cref="Cancelled"/> sends the note to Whisper instead.</summary>
public enum GeminiFailure
{
    /// <summary>No `gemini` on the PATH (nor in npm's global folder).</summary>
    NotFound,

    /// <summary>No answer within <see cref="GeminiCall.TimeoutFor"/> the note's length; the CLI was ended.</summary>
    TimedOut,

    /// <summary>It ran and failed: a nonzero exit, an error object, no words, or it could not be started.</summary>
    Failed,

    /// <summary>
    /// It answered with more words than speech of the note's length could hold (GeminiReply.Read): a comment, an
    /// explanation, or an answer to the note in place of its words.
    /// </summary>
    Wordy,

    /// <summary>The note was thrown away (Esc while it was being written down); the CLI was ended and nothing follows.</summary>
    Cancelled,
}

/// <summary>A failed Gemini call: its kind, and the detail behind it (the CLI's own message, for the trace and the line).</summary>
public sealed record GeminiProblem(GeminiFailure Kind, string Detail);
