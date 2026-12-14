using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Claude;

// THE MAIN PC'S GIST (Deskbar task 8875a256; MainPc in Core says what the main PC is and why it lives on GitHub). One private
// gist of the signed-in login holds one file, MainPc.FileName, naming the PC that takes threads labelled claude. Every
// Deskbar with that login reads it once a minute (App.MainPc.cs); "Make this PC the main one" writes it.
//
// Found by its FILE NAME among the signed-in login's gists on EVERY read, never by an id kept from before, for two reasons
// (review of the first cut): should two gists ever hold the file (two PCs made main at once before either saw the other's
// gist, or a copy made by hand), every PC must follow the SAME one, so the oldest by creation wins on every PC; and a PC
// signed in to gh as another login since must follow that login's gist, not the old one, which a secret gist's id would
// still open. Both questions (the list, then the gist) are asked with their last ETag (Conditional), so a minute in which
// nothing changed costs nothing of the hourly budget. No gist holding the file means nobody is main.
//
// Needs gh's `gist` scope, which `gh auth login` grants by default. Without it every read fails, and the caller keeps what it
// last read: a PC never starts taking threads because it could not read the gist.
public static partial class GitHubCli
{
    // The file's text, or "" when the gist has no such file (somebody edited it by hand).
    static readonly string ContentJq = $".files[\"{MainPc.FileName}\"].content // \"\"";

    // The login's gists that hold the file, one line each: the creation time (ISO 8601, so it sorts as text), a space, the id.
    static readonly string FindJq = $".[] | select(.files[\"{MainPc.FileName}\"] != null) | \"\\(.created_at) \\(.id)\"";

    /// <summary>
    /// What the login's gist says now: the gist's id (None when there is no gist) and the main PC it names (None when there
    /// is no gist, or the gist names nobody). A failure when gh is missing or signed out, GitHub cannot be reached, or the
    /// file is not Deskbar's JSON.
    /// </summary>
    public static async Task<Result<(Maybe<string> GistId, Maybe<MainPcMark> Mark)>> ReadMainPc()
    {
        if (Find() is not { HasValue: true } gh) return Result.Failure<(Maybe<string>, Maybe<MainPcMark>)>(NoGh);
        var found = await FindGist(gh.Value);
        if (found.IsFailure) return Result.Failure<(Maybe<string>, Maybe<MainPcMark>)>(found.Error);
        if (found.Value.HasNoValue) return (Maybe<string>.None, Maybe<MainPcMark>.None);
        var read = await ReadGist(gh.Value, found.Value.Value);
        return read.IsSuccess
            ? (found.Value, read.Value)
            : Result.Failure<(Maybe<string>, Maybe<MainPcMark>)>(read.Error);
    }

    /// <summary>
    /// Names <paramref name="mark"/> as the main PC: writes the file into the gist <paramref name="known"/> when there is one,
    /// or makes a new private gist. Returns the gist's id. The caller reads first (ReadMainPc), so a PC that has never seen the
    /// gist another PC made writes into that one rather than making a second.
    /// </summary>
    public static async Task<Result<string>> WriteMainPc(Maybe<string> known, MainPcMark mark)
    {
        var files = new JsonObject { [MainPc.FileName] = new JsonObject { ["content"] = MainPc.Json(mark) } };
        if (known.HasValue)
        {
            var edited = await RunWithBody(
                new JsonObject { ["description"] = MainPc.GistDescription, ["files"] = files.DeepClone() }.ToJsonString(),
                file => ["api", "-X", "PATCH", $"gists/{known.Value}", "--input", file, "--jq", ".id"]);
            // A gist deleted since the read: make a new one, as when there was none.
            if (edited.IsSuccess || !IsNotFound(edited.Error)) return edited.Map(id => id.Trim());
        }
        return (await RunWithBody(
                new JsonObject { ["description"] = MainPc.GistDescription, ["public"] = false, ["files"] = files }.ToJsonString(),
                file => ["api", "-X", "POST", "gists", "--input", file, "--jq", ".id"]))
            .Map(id => id.Trim())
            .Ensure(id => id.Length > 0, "GitHub made the gist but answered no id");
    }

    // The mark the gist holds, None when the gist has no such file. Asked with the last ETag (Conditional), keyed per gist.
    static async Task<Result<Maybe<MainPcMark>>> ReadGist(string gh, string id)
    {
        var content = await Conditional(gh, $"main-pc:{id}", $"gists/{id}", ContentJq);
        if (content.IsFailure) return Result.Failure<Maybe<MainPcMark>>(content.Error);
        // --jq prints a string raw, with a newline after it; an empty file reads as no mark.
        var text = content.Value.Trim();
        return text.Length == 0 ? Maybe<MainPcMark>.None : MainPc.Parse(text).Map(Maybe.From);
    }

    // The OLDEST of the login's gists holding the file (see the head of this file), or None. The first page is asked with its
    // last ETag (Conditional), so it costs nothing while the login's gists did not change; the 2026-12-14 work on this ran
    // into the login's hourly budget exhausted, and this runs every minute on every PC. Only when that page is full are the
    // rest read too, paginated and at full cost: a login with more than a hundred gists, which is rare.
    static async Task<Result<Maybe<string>>> FindGist(string gh)
    {
        var first = await Conditional(gh, "main-pc:find", "gists?per_page=100", FindPageJq);
        if (first.IsFailure) return Result.Failure<Maybe<string>>(first.Error);
        var lines = Lines(first.Value);
        if (!lines.Contains($"{CountPrefix}100", StringComparer.Ordinal)) return Oldest(lines);
        return (await new ClaudeCli(gh).Run(["api", "--paginate", "gists?per_page=100", "--jq", FindJq], null, Timeout))
            .Map(all => Oldest(Lines(all)));
    }

    static string[] Lines(string output) => output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // The id on the line with the earliest creation time; the count line, and anything not "time id", is skipped.
    static Maybe<string> Oldest(IEnumerable<string> lines) =>
        lines.Where(line => !line.StartsWith(CountPrefix, StringComparison.Ordinal))
            .Select(line => line.Split(' ', 2))
            .Where(parts => parts.Length == 2 && parts[1].Length > 0)
            .OrderBy(parts => parts[0], StringComparer.Ordinal)
            .Select(parts => parts[1])
            .TryFirst();

    // The first page's jq: the "time id" lines, then one line "count:N" with the page's length, so FindGist can tell a full
    // page (more may follow) from the last one. A creation time never starts with the prefix.
    const string CountPrefix = "count:";
    static readonly string FindPageJq = $"({FindJq}), \"{CountPrefix}\\(length)\"";
}
