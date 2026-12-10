using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// AUTO MODE'S REFUSAL BECOMES THE USER'S QUESTION (task 686bc5c6, Petre: "if auto mode refuses, session should change to
// such that i approve the command; then take it back to auto").
//
// What happened before: auto mode's classifier refused a call (on 2026-12-10 a session's production re-file, "Destructive
// or Unwanted Actions"), the session was told so, and the best it could do was ask the user to type the command with `!`
// himself. About 480 refusals over the transcripts on this machine by that day. Claude Code has no setting that turns a
// refusal into a prompt, and no hook can reverse one (hooks reference, read 2026-12-10). What it does have:
//
//   * a PermissionDenied hook, run when auto mode refuses a call, with the call's tool_name and tool_input. Its only
//     answer is `retry: true`, which tells the model it may try the call again;
//   * a PreToolUse hook's `permissionDecision: "ask"`, which sends the call to the permission dialog instead of the
//     classifier. Measured 2026-12-10 on Claude Code 2.1.341 with an interactive probe session in auto mode: the call went
//     to the PermissionRequest hook, the one Deskbar's card hangs on, and the session stayed in auto mode.
//
// So the two together: the PermissionDenied hook RECORDS the refused call here and answers retry; when the session makes
// the same call again, the PreToolUse hook TAKES it from here and answers "ask". The user then approves or denies it on
// the task's card (or in the terminal), and the session never left auto mode, so there is nothing to switch back.
//
// "The same call" is the tool's name plus its input, with the model's free-text description left out (it is rewritten on a
// retry), and for a shell tool its command alone (a retry may change the timeout or the background flag). A record is
// taken once and lapses after Lifetime, so a refusal the session never retried does not wait to ambush a later call.
//
// THE MARKER FILE. The PreToolUse entry runs before EVERY tool call of every session, so its script must not reach Deskbar
// unless there is something to take: it looks for <session id>.refused in the comment inbox's folder first, as the mail
// hook looks for its .now.md (ClaudeSkill.RetryScript), and only then calls `claude-retry`. The file exists exactly while
// the session has a record here. Records live in memory only: after a restart the marker is still there, the next call
// finds nothing to take, and the marker goes (Take always rewrites it to the truth), which costs one call on the pipe.
//
// Requests run on the UI thread one at a time (RemoteControl), so this needs no lock.
public sealed class RefusedCalls(string folder, Func<DateTimeOffset> now)
{
    /// <summary>How long a refused call waits for its retry. A model retries at once or not at all.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>The most records one session holds; the oldest goes first. Refusals come one at a time, a few a day.</summary>
    public const int MostPerSession = 20;

    /// <summary>The marker file's extension, beside the inbox's own files (CommentInbox names none like it).</summary>
    public const string MarkerExtension = ".refused";

    // A session id becomes a file name, so CommentInbox's rule for one applies.
    static readonly Regex PlainName = new(@"^[A-Za-z0-9_-][A-Za-z0-9._-]{0,99}$", RegexOptions.Compiled);

    // The shell tools, whose input is keyed by its command alone.
    static readonly string[] ShellTools = ["Bash", "PowerShell"];

    ImmutableDictionary<string, ImmutableList<(string Key, DateTimeOffset At)>> records =
        ImmutableDictionary<string, ImmutableList<(string Key, DateTimeOffset At)>>.Empty;

    /// <summary>
    /// The call a hook's JSON names, as a key two hooks of the same call share: tool_name, then tool_input with its
    /// description left out (a shell tool's command alone). None when the JSON names no tool or no input object.
    /// </summary>
    public static Maybe<string> KeyOf(JsonElement root) =>
        root.TryGetProperty("tool_name", out var tool) && tool.ValueKind == JsonValueKind.String
        && root.TryGetProperty("tool_input", out var input) && input.ValueKind == JsonValueKind.Object
            ? InputKey(tool.GetString()!, input).Map(key => $"{tool.GetString()}\u001f{key}")
            : Maybe<string>.None;

    static Maybe<string> InputKey(string tool, JsonElement input) =>
        ShellTools.Contains(tool)
            ? input.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.String
                ? command.GetString()!
                : Maybe<string>.None
            : JsonNode.Parse(input.GetRawText()) is JsonObject copy
                ? Without(copy, "description").ToJsonString()
                : Maybe<string>.None;

    static JsonObject Without(JsonObject node, string name)
    {
        node.Remove(name);
        return node;
    }

    /// <summary>
    /// Notes a refused call of <paramref name="session"/> and puts its marker down. False for a session id unsafe as a
    /// file name, or when the marker could not be written: the retry script would then never reach Deskbar, so the
    /// session must not be told to retry (review of the branch).
    /// </summary>
    public bool Record(string session, string key)
    {
        if (!PlainName.IsMatch(session)) return false;
        // The same call refused again (its retry never reached Deskbar) replaces its record rather than adding a second,
        // which would make the call ask a second time after the user approved it (review of the branch).
        var kept = Live(session).RemoveAll(record => record.Key == key).Add((key, now()));
        records = records.SetItem(session, kept.Count > MostPerSession ? kept.RemoveRange(0, kept.Count - MostPerSession) : kept);
        return Mark(session);
    }

    /// <summary>
    /// Drops every record of <paramref name="session"/> and its marker: the session ended, so no retry of its can come
    /// (SessionEnd), and nothing would otherwise take the marker away.
    /// </summary>
    public void Forget(string session)
    {
        if (!PlainName.IsMatch(session)) return;
        records = records.Remove(session);
        Mark(session);
    }

    /// <summary>
    /// Whether <paramref name="key"/> is a call of <paramref name="session"/> auto mode refused within Lifetime; taken if
    /// so, so it asks once. Lapsed records go either way, and the marker is left down only while records remain.
    /// </summary>
    public bool Take(string session, string key)
    {
        if (!PlainName.IsMatch(session)) return false;
        var live = Live(session);
        var found = live.FindIndex(record => record.Key == key);
        var left = found >= 0 ? live.RemoveAt(found) : live;
        records = left.IsEmpty ? records.Remove(session) : records.SetItem(session, left);
        Mark(session);
        return found >= 0;
    }

    /// <summary>Whether the session holds a record (for the tests and the trace).</summary>
    public bool Holds(string session) => !Live(session).IsEmpty;

    /// <summary>Where a session's marker is: the file the retry script looks for.</summary>
    public string MarkerOf(string session) => Path.Combine(folder, session + MarkerExtension);

    ImmutableList<(string Key, DateTimeOffset At)> Live(string session) =>
        records.TryGetValue(session, out var list)
            ? list.RemoveAll(record => now() - record.At > Lifetime)
            : ImmutableList<(string Key, DateTimeOffset At)>.Empty;

    // The marker follows the records: there while the session has one, gone otherwise. A disk problem only costs the
    // feature for that call (no marker: the retry goes to the classifier again, as before this existed; a marker left
    // behind: one extra call on the pipe, which removes it).
    // Whether the marker now says what the records say.
    bool Mark(string session)
    {
        try
        {
            var marker = MarkerOf(session);
            if (records.ContainsKey(session))
            {
                Directory.CreateDirectory(folder);
                if (!File.Exists(marker)) File.WriteAllText(marker, "");
            }
            else if (File.Exists(marker)) File.Delete(marker);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
