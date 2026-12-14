using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// APPROVING A PROJECT'S MCP SERVERS WITHOUT A TERMINAL, THE PURE HALF (Deskbar task e0324eb0; Petre: "can we handle the mcp
// server request in the terminal without opening it?", and his pick "Ask on the task").
//
// THE QUESTION. A repository's .mcp.json names MCP servers, and Claude Code runs none of them until the person approves it
// once for that folder. A background session (`claude --bg`) has no screen to ask on, so it stops at the question before
// its first turn and waits for good (WaitingAtStart, Deskbar-reports #32; HostedBook.WaitingProblem for a server's).
// Until now the only answer was a terminal: Open attached one, or `claude agents`, select, Enter.
//
// WHERE THE ANSWER LIVES (measured on 2026-12-13 with CLI 2.1.346, probe folders under .superpowers/mcp-probe):
//   * The dialog's own answer is written to the folder's .claude/settings.local.json, as "enabledMcpjsonServers" (a
//     repository approved this way on Petre's machine has its four servers listed there) or "disabledMcpjsonServers".
//   * A start in a folder whose settings.local.json lists the server under either name never asks: listed as enabled it
//     starts with the server, listed as disabled it starts without it. `--settings` with the same key works too.
//   * The same lists written into ~/.claude.json's projects entry (where trust lives, ClaudeTrust) are NOT read: the
//     question still showed, the entries were still in the file afterwards. Do not move the answer there.
//   * `claude respawn <id>` restarts a session that waits on the question with the same session id and its original
//     prompt; after the answer was written it ran at once and wrote its transcript. So answering needs no new session.
//
// WHAT COUNTS AS ANSWERED. A server is decided when any settings file Claude Code reads lists it as enabled or disabled
// (the user's ~/.claude/settings.json, the project's .claude/settings.json, its settings.local.json). The rest of
// .mcp.json's servers are what the question is about (Pending). Petre's own user settings disable the Deskbar repository's
// serena that way, so a server named there is never asked about again. enableAllProjectMcpServers is NOT taken as an
// answer: on the machine of Deskbar-reports #32 setting it did not get a session past the question (WaitingAtStart), so a
// session can wait with it set, and naming the servers explicitly is what was measured to work.
//
// WRITING. Only settings.local.json is ever written, the file Claude Code's own dialog writes, which is the person's own
// and git-ignored by Claude Code's convention. Every other key in it stays as it was; the chosen names join one list and
// leave the other, so "Start without them" after an earlier "Use them" does not leave a server in both. Text that is not
// a JSON object is refused, never overwritten. The disk half is McpApprovalFile in Deskbar.Hosting.
public static class McpApproval
{
    /// <summary>The key of the approved servers in a settings file, as Claude Code's dialog writes it.</summary>
    public const string EnabledKey = "enabledMcpjsonServers";

    /// <summary>The key of the refused servers in a settings file.</summary>
    public const string DisabledKey = "disabledMcpjsonServers";

    /// <summary>
    /// The names of the servers in the text of a .mcp.json (the keys of its "mcpServers" object), in the file's order;
    /// none for a missing file or text that is not such an object.
    /// </summary>
    public static IReadOnlyList<string> Servers(string? mcpJson) =>
        Parse(mcpJson).Map(root => root["mcpServers"] is JsonObject servers
                ? servers.Select(pair => pair.Key).Where(name => name.Trim().Length > 0).ToList()
                : [])
            .GetValueOrDefault([]);

    /// <summary>
    /// The servers of <paramref name="mcpJson"/> that no settings text in <paramref name="settings"/> decides yet: not in
    /// any enabled or disabled list (enableAllProjectMcpServers decides nothing, see the header). A settings text that is
    /// missing or unreadable decides nothing. Names compare exactly, as Claude Code compares them.
    /// </summary>
    public static IReadOnlyList<string> Pending(string? mcpJson, IEnumerable<string?> settings)
    {
        var read = settings.Select(text => Parse(text)).Where(found => found.HasValue).Select(found => found.Value).ToList();
        var decided = read.SelectMany(root => Names(root, EnabledKey).Concat(Names(root, DisabledKey))).ToHashSet(StringComparer.Ordinal);
        return Servers(mcpJson).Where(name => !decided.Contains(name)).ToList();
    }

    /// <summary>
    /// The text of a settings.local.json with <paramref name="names"/> answered: added to enabledMcpjsonServers when
    /// <paramref name="use"/>, to disabledMcpjsonServers otherwise, and taken out of the other list; every other key as it
    /// was. A missing or empty text is a new file holding only that list. Text that is not a JSON object is a failure: it is
    /// the person's file, and it is left alone. So is one with comments, which a rewrite would drop.
    /// </summary>
    public static Result<string> Answered(string? localSettings, IReadOnlyList<string> names, bool use) =>
        names.Count == 0 ? Result.Failure<string>("No MCP server to answer for.")
        : Parse(localSettings, comments: false).ToResult("settings.local.json is not a JSON object Deskbar can rewrite as it is (or it has comments), so it was left alone.")
            .Map(root =>
            {
                var (into, outOf) = use ? (EnabledKey, DisabledKey) : (DisabledKey, EnabledKey);
                root[into] = List(Names(root, into).Concat(names).Distinct(StringComparer.Ordinal));
                // The other list only loses the names, and is left out of the file when nothing else was in it.
                if (root.ContainsKey(outOf))
                {
                    var kept = Names(root, outOf).Where(name => !names.Contains(name, StringComparer.Ordinal)).ToList();
                    if (kept.Count == 0) root.Remove(outOf);
                    else root[outOf] = List(kept);
                }
                return root.ToJsonString(Written) + "\n";
            });

    // ONE ANSWER PER REPOSITORY, NOT PER WORKTREE (Deskbar task 534e52bb, Deskbar-reports #104 to #106). Claude Code keeps
    // the answer in the folder's own settings.local.json, and a hosted fresh start runs in a NEW worktree every time
    // (<clone>\.claude\worktrees\remote-main-<task>, HostedClones.ForFreshStart). So a repository whose .mcp.json names
    // servers nobody decided user-wide asked again on every task: on IT-PC094 the stock repository's eight servers were
    // approved in three task worktrees and asked about in the other four, while the Deskbar repository's one server
    // (serena) is refused in the user's settings and never asks. Petre's tasks started, another person's waited.
    // The answer is therefore also kept in the main checkout's settings.local.json, and a new worktree takes the main
    // checkout's answers before its session starts (McpApprovalFile.Answer and Inherit). The main checkout is the person's
    // own folder on that PC and Claude Code reads the same file there, so it means what it already meant.

    /// <summary>
    /// The main checkout a worktree folder belongs to when it sits where Claude Code and Deskbar put task worktrees,
    /// <c>&lt;main&gt;\.claude\worktrees\&lt;name&gt;</c>; none for any other folder. Only the path is read.
    /// </summary>
    public static Maybe<string> MainCheckoutOf(string folder)
    {
        var parts = folder.TrimEnd('\\', '/').Split('\\', '/');
        return parts.Length >= 4
               && string.Equals(parts[^3], ".claude", StringComparison.OrdinalIgnoreCase)
               && string.Equals(parts[^2], "worktrees", StringComparison.OrdinalIgnoreCase)
               && parts[^1].Length > 0
            // Joined back with the folder's own separator: a Linux server's folder (/home/...) has no backslash, and
            // joining it with one named a folder that does not exist (Deskbar task 8495fd3e, the Linux CI run).
            ? string.Join(folder.Contains('\\') ? '\\' : '/', parts[..^3])
            : Maybe<string>.None;
    }

    /// <summary>
    /// Of the <paramref name="pending"/> servers, the ones the main checkout's settings.local.json text already answers:
    /// those it approves (<c>Use</c>) and those it refuses (<c>Without</c>). A name in both lists counts as refused, the
    /// safer reading. A missing or unreadable text answers nothing.
    /// </summary>
    public static (IReadOnlyList<string> Use, IReadOnlyList<string> Without) Carried(IReadOnlyList<string> pending, string? mainLocal) =>
        Parse(mainLocal).Map(root =>
            {
                var refused = Names(root, DisabledKey).ToHashSet(StringComparer.Ordinal);
                var approved = Names(root, EnabledKey).Where(name => !refused.Contains(name)).ToHashSet(StringComparer.Ordinal);
                return ((IReadOnlyList<string>)pending.Where(approved.Contains).ToList(),
                        (IReadOnlyList<string>)pending.Where(refused.Contains).ToList());
            })
            .GetValueOrDefault(([], []));

    // The strings of a list in a settings object; none when the key is missing or is not a list of strings.
    static IEnumerable<string> Names(JsonObject root, string key) =>
        root[key] is JsonArray list
            ? list.OfType<JsonValue>().Select(value => value.TryGetValue<string>(out var name) ? name : null).OfType<string>().ToList()
            : [];

    static JsonArray List(IEnumerable<string> names) => new(names.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray());

    // How Claude Code writes its settings files: two spaces, "\n" line ends, text as it is (ClaudeTrust.Written's reasons).
    static readonly JsonSerializerOptions Written = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // The text's root object; a new, empty one for a missing or empty text; none for anything that is not an object. Never
    // throws: a duplicate key is an ArgumentException, not a JsonException (ClaudeTrust.Parse).
    // `comments`: whether comments and trailing commas are read past (reading what decides) or refused (before a rewrite).
    static Maybe<JsonObject> Parse(string? json, bool comments = true)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonObject();
        try
        {
            var options = comments
                ? new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }
                : new JsonDocumentOptions();
            var root = JsonNode.Parse(json, documentOptions: options) as JsonObject;
            _ = root?.Count;
            return root ?? Maybe<JsonObject>.None;
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        {
            return Maybe<JsonObject>.None;
        }
    }
}
