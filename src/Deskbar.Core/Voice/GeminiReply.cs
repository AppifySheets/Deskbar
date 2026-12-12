using System.Text.Json;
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
// that starts with '{' onwards.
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

    // The JSON object: the whole text when it starts with '{', otherwise from the first line that does (a leading line of
    // chatter). A document that is not an object fails too. The JsonDocument is cloned out of its using, so nothing pooled
    // is kept alive.
    static Result<JsonElement> Root(string text)
    {
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length == 0) return Result.Failure<JsonElement>("Gemini printed nothing.");
        var start = trimmed.StartsWith('{')
            ? 0
            : trimmed.Split('\n').Select(line => line.TrimStart()).ToList() is var lines
              && lines.FindIndex(line => line.StartsWith('{')) is var at and >= 0
                ? trimmed.IndexOf(lines[at], StringComparison.Ordinal)
                : -1;
        if (start < 0) return Result.Failure<JsonElement>("Gemini's reply was not JSON.");
        try
        {
            using var document = JsonDocument.Parse(trimmed[start..]);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? Result.Success(document.RootElement.Clone())
                : Result.Failure<JsonElement>("Gemini's reply was not a JSON object.");
        }
        catch (JsonException)
        {
            return Result.Failure<JsonElement>("Gemini's reply was not JSON.");
        }
    }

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

    /// <summary>No answer within <see cref="GeminiCall.Timeout"/>; the CLI was ended.</summary>
    TimedOut,

    /// <summary>It ran and failed: a nonzero exit, an error object, no words, or it could not be started.</summary>
    Failed,

    /// <summary>The note was thrown away (Esc while it was being written down); the CLI was ended and nothing follows.</summary>
    Cancelled,
}

/// <summary>A failed Gemini call: its kind, and the detail behind it (the CLI's own message, for the trace and the line).</summary>
public sealed record GeminiProblem(GeminiFailure Kind, string Detail);
