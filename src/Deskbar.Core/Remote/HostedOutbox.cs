using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;
using Deskbar.Core.Persistence;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Remote;

// THE SERVER'S OUTBOX (remote sessions step 4, plan docs/superpowers/plans/2026-12-10-remote-sessions-step4.md, PR B).
//
// While the PC that owns a hosted session's task is away (asleep, off the network, or slow to answer), what the session
// reports must not be lost: a status line, a question, `task done`, a pull request it opened. Those calls are written here,
// in order, and the client applies them through the same handlers when it is back (OutboxFrom, OutboxEntries), so its
// rules still decide them, only later.
//
// The file is outbox.jsonl in the server's remote state folder: one entry per line, appended and flushed to disk before
// the session is answered "queued", so an answer the session got is never a promise the file does not keep. The next
// sequence number is kept in outbox.seq, never worked out from the lines left (review V5): once the client has
// acknowledged everything the lines are gone, and a server restart must not start counting at 1 again, or the client,
// which remembers the last number it applied, would skip every new entry as already applied.
//
// Thread-safe (one lock); the file work is small and done under it, so two appends cannot interleave their lines.
public sealed class HostedOutbox
{
    // A batch of entries in one message stays well under the link's frame limit (LinkWire.MaxFrame, 1 MB); a single call
    // is at most HostedCallFallback.SendLimit, so one entry always fits on its own.
    public const int BatchBytes = 256 * 1024;

    // An entry older than this is dropped unapplied (review of PR B, finding 4): a client that never takes the outbox (one
    // on an older build, or one unpaired) must not have week-old reports replayed into its tasks the day it updates, and
    // the client's memory of calls it ran (HostedApplied.KeepRan, 7 days) must outlast every entry, or a call that ran
    // live and was also queued could run twice.
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(3);

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    readonly string path;
    readonly string seqPath;
    readonly Func<DateTimeOffset> now;
    readonly Action<string> trace;
    readonly object gate = new();
    List<OutboxEntry> entries;
    long next;

    public HostedOutbox(string folder, Func<DateTimeOffset> now, Action<string> trace)
    {
        path = Path.Combine(folder, "outbox.jsonl");
        seqPath = Path.Combine(folder, "outbox.seq");
        this.now = now;
        this.trace = trace;
        var (read, clean) = ReadEntries();
        entries = read;
        // A torn or unreadable line is rewritten away now (review of PR B, finding 6): the next append would otherwise go
        // on straight after the fragment, which has no line end, and that entry would be lost at the restart after.
        if (!clean) Rewrite();
        var stored = DurableFile.Read(seqPath, text => long.Parse(text.Trim(), System.Globalization.CultureInfo.InvariantCulture), 1L, trace)
            .GetValueOrDefault(1L);
        // The larger of the two, so a seq file lost or older than the lines still never hands out a number twice.
        next = Math.Max(stored, entries.Count == 0 ? 1 : entries[^1].Seq + 1);
    }

    /// <summary>Whether entries wait for the client's acknowledgement. While they do, new calls queue behind them (V4).</summary>
    public bool Any
    {
        get { lock (gate) { Expire(); return entries.Count > 0; } }
    }

    /// <summary>
    /// Appends a call; the entry is on disk when this returns. Its seq, and whether it is the only entry (worked out under
    /// the same lock as the append, so an acknowledgement that empties the outbox in between cannot hide that it must be
    /// sent: review of PR B, finding 1). A failure when the disk refused it.
    /// </summary>
    public Result<(long Seq, bool First)> Append(string kind, ProxyCall call)
    {
        lock (gate)
        {
            Expire();
            var first = entries.Count == 0;
            var entry = new OutboxEntry(next, kind, call, now());
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                // The seq first: a crash between the two leaves a number skipped, never one used twice.
                DurableFile.Write(seqPath, (next + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
                using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
                {
                    var line = new UTF8Encoding(false).GetBytes(JsonSerializer.Serialize(entry, Json) + "\n");
                    stream.Write(line);
                    stream.Flush(flushToDisk: true);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Result.Failure<(long, bool)>($"the outbox could not be written: {e.Message}");
            }
            entries = [.. entries, entry];
            next++;
            return (entry.Seq, first);
        }
    }

    /// <summary>The client applied everything up to `seq`: those entries go, from memory and from the file.</summary>
    public void Acknowledged(long seq)
    {
        lock (gate)
        {
            if (!entries.Any(e => e.Seq <= seq)) return;
            entries = entries.Where(e => e.Seq > seq).ToList();
            Rewrite();
        }
    }

    // Entries past MaxAge go (under the lock).
    void Expire()
    {
        var cut = now() - MaxAge;
        if (!entries.Any(e => e.At < cut)) return;
        trace($"hosted outbox: {entries.Count(e => e.At < cut)} entries older than {MaxAge.TotalDays} days dropped unapplied");
        entries = entries.Where(e => e.At >= cut).ToList();
        Rewrite();
    }

    // The file rewritten from the entries in memory (under the lock, or from the constructor). A failure leaves the memory
    // right and the file with lines the client skips by seq after a restart: traced, not failed.
    void Rewrite()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            DurableFile.Write(path, string.Concat(entries.Select(e => JsonSerializer.Serialize(e, Json) + "\n")));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            trace($"hosted outbox: {path} not rewritten: {e.Message}");
        }
    }

    /// <summary>The entries after `seq`, in order, as many as fit one message (at least one when there is any).</summary>
    public IReadOnlyList<OutboxEntry> After(long seq)
    {
        lock (gate)
        {
            var batch = new List<OutboxEntry>();
            var bytes = 0;
            Expire();
            foreach (var entry in entries.Where(e => e.Seq > seq))
            {
                var size = JsonSerializer.Serialize(entry, Json).Length;
                if (batch.Count > 0 && bytes + size > BatchBytes) break;
                batch.Add(entry);
                bytes += size;
            }
            return batch;
        }
    }

    // The lines on disk, and whether all of them read and the file ends a line (clean); an unreadable line is traced and
    // skipped (a torn last line from a crash mid-append).
    (List<OutboxEntry> Entries, bool Clean) ReadEntries()
    {
        try
        {
            if (!File.Exists(path)) return ([], true);
            var text = File.ReadAllText(path);
            var lines = text.Split('\n').Where(l => l.Trim().Length > 0).ToList();
            var read = lines
                .Select(l =>
                {
                    try { return JsonSerializer.Deserialize<OutboxEntry>(l, Json); }
                    catch (JsonException e) { trace($"hosted outbox: a line of {path} not read: {e.Message}"); return null; }
                })
                .OfType<OutboxEntry>()
                .OrderBy(e => e.Seq)
                .ToList();
            return (read, read.Count == lines.Count && (text.Length == 0 || text.EndsWith('\n')));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            trace($"hosted outbox: {path} not read: {e.Message}");
            return ([], true);
        }
    }
}

// WHAT A HOSTED SESSION IS TOLD WHILE ITS PC IS AWAY (step 4, PR B; the design's "While the link is down"). Replaces PR A's
// fallbacks for a client that keeps the outbox (LinkFeatures.HostedOutbox):
// - a command that changes the task, and a `gh pr create` or `gh issue create` (which attach to the task), is queued;
// - `task show` is answered from the task as the client last sent it (HostedTask), `task link` from the id alone, and
//   every other read (`list`, `family`, `overview`, `stats`, `cost`) says the PC is away: it is not queued (review of PR B,
//   finding 8), since an answer hours later reaches no one;
// - SessionStart is answered with that task too, saying the PC is away;
// - every other hook (a prompt, a notification, a Stop, the end) is answered quietly and kept nowhere: replayed hours later
//   it would stamp a prompt or a reply at the wrong time (review V13). The plan queued a Stop as a "stop-check"; dropped
//   (review of PR B, finding 7): the Stop hook's checks read the session's transcript, which stays on the server, and its
//   blink and turn's end would land hours late.
public static class HostedAway
{
    public enum Road { Queue, Read, Briefing, Quiet }

    // The `task` verbs that only read (RemoteControl.Tasks.cs); every other one changes the task and is queued.
    // merge-commands is the merge-commands skill's read: queued, it would answer exit 0 with no list, and sit in the outbox.
    static readonly string[] Reads = ["show", "list", "link", "family", "overview", "stats", "cost", "costs", "merge-commands", "health"];
    // The `project` verbs that only read (RemoteControl.Projects.cs); `suggest` is a read too, unless it says --apply.
    // set, remove, rename and suggest only fail since Deskbar task 715d31b6 (projects are the bar's groups): on the read
    // road an older session's call gets that answer now, instead of "queued" and a replay that fails where nobody sees it.
    static readonly string[] ProjectReads = ["list", "merge-commands", "merge-loop", "set", "remove", "rename", "suggest"];

    /// <summary>Which road a call that cannot reach its PC takes, from its arguments (verb first).</summary>
    public static Road RoadOf(IReadOnlyList<string> args)
    {
        if (args.Count == 0) return Road.Quiet;
        if (args[0] == ControlArguments.ClaudeHookVerb)
        {
            var hook = HookJson(args);
            var name = (string?)hook?["hook_event_name"];
            return name switch
            {
                "SessionStart" => Road.Briefing,
                "PostToolUse" when ((string?)hook?["tool_input"]?["command"] ?? "") is var command
                    && (command.Contains("gh pr create", StringComparison.Ordinal) || command.Contains("gh issue create", StringComparison.Ordinal))
                    => Road.Queue,
                _ => Road.Quiet,
            };
        }
        if (args[0].Equals("task", StringComparison.OrdinalIgnoreCase))
            // `red-main holds` is a read too (Deskbar-reports #172), though red-main take and share change the task: queued, its
            // "queued" line would read as a reason to hold the merge.
            return args.Count > 1 && Reads.Contains(args[1], StringComparer.OrdinalIgnoreCase)
                || args.Count > 2 && args[1].Equals("red-main", StringComparison.OrdinalIgnoreCase) && args[2].Equals("holds", StringComparison.OrdinalIgnoreCase)
                ? Road.Read : Road.Queue;
        // `project` and `goal` (Deskbar-reports #132 and #133): their reads have no copy on this PC to answer from, so they
        // take the read road and say the PC that owns the tasks is away; queued, `project list` would answer "queued" with
        // no list. A project's changes (open, fold, snooze) queue like a task's.
        // EVERY `goal` call takes the read road, its changes included (review of the fix): `goal add` without a period,
        // `goal carry` and `goal prompt dismiss` work out "this week" when they run, so one queued on Sunday and replayed on
        // Monday would land in the wrong week. Refused while away, the session can make it again once the PC is back.
        if (args[0].Equals("project", StringComparison.OrdinalIgnoreCase))
            return args.Count > 1 && ProjectReads.Contains(args[1], StringComparer.OrdinalIgnoreCase) ? Road.Read : Road.Queue;
        if (args[0].Equals("goal", StringComparison.OrdinalIgnoreCase))
            return Road.Read;
        return Road.Queue;
    }

    /// <summary>
    /// Whether the call is a session's SessionStart hook: what tells the server that an ended hosted session runs again
    /// (HostedBook.StartedAgain, Deskbar-reports #121).
    /// </summary>
    public static bool IsSessionStart(IReadOnlyList<string> args) =>
        args.Count > 0 && args[0] == ControlArguments.ClaudeHookVerb
        && HookJson(args) is JsonObject hook && hook["hook_event_name"] is JsonValue name
        && name.TryGetValue<string>(out var text) && text == "SessionStart";

    /// <summary>The answer for a queued call: quiet for a hook, a plain "queued" for a command.</summary>
    public static ControlReply Queued(bool hook, string machine) =>
        hook ? HostedCallFallback.Quiet : new ControlReply(ControlReply.Ok,
            $"Queued for {machine}, the PC that owns this task: it is away now, and the command reaches the task when it is back. " +
            "Nothing more to do for it.");

    /// <summary>A read answered from the task as the client last sent it (none known: say so).</summary>
    public static ControlReply Read(IReadOnlyList<string> args, Guid taskId, Maybe<string> record, string machine)
    {
        // `task show --all <id>` (Deskbar-reports #189) puts a flag before the id: taken out first, or the id would be cut off
        // with it and another task's id would be answered with this session's own task.
        var all = args.Contains("--all");
        var words = args.Skip(1).Where(w => w != "--all").TakeWhile(w => !w.StartsWith("--", StringComparison.Ordinal)).ToList();
        // Only a `task` read has a record here; a `project` read or any `goal` call is the task list's, made once it is back.
        if (!args[0].Equals("task", StringComparison.OrdinalIgnoreCase))
            return ControlReply.Fail($"{machine}, the PC that owns the tasks, is away; `{string.Join(' ', args.Take(1).Concat(words))}` waits for it: run it again once it is back. Nothing was queued.");
        if (words is ["link", var id] && Guid.TryParse(id, out var linked)) return new(ControlReply.Ok, TaskLink.Markdown(linked));
        if (words is ["link"]) return new(ControlReply.Ok, TaskLink.Markdown(taskId));
        if (words is not ["show", ..])
            return ControlReply.Fail($"{machine}, the PC that owns the tasks, is away; `task {string.Join(' ', words)}` is answered once it is back. Nothing was queued.");
        // Another task than the session's own is not known here: only the session's task is sent over.
        if (words is ["show", var other] && !taskId.ToString("D").StartsWith(other.Trim(), StringComparison.OrdinalIgnoreCase))
            return ControlReply.Fail($"{machine}, the PC that owns the tasks, is away; only this session's own task is known here until it is back.");
        return record.HasValue
            ? new(ControlReply.Ok, $"{machine}, the PC that owns this task, is away; this is the task as it last sent it{(all ? ", its latest history only (--all needs that PC back)" : "")}:\n{record.Value}")
            : ControlReply.Fail($"{machine}, the PC that owns this task, is away, and has not sent the task yet. Try again later.");
    }

    /// <summary>SessionStart while the PC is away: the hook's context, the task as last sent.</summary>
    public static ControlReply Briefing(Maybe<string> record, string machine) =>
        new(ControlReply.Ok, RemoteControl.MailContext("SessionStart",
            $"This session works for a task on {machine}, which is away now. Your `deskbar task` commands are queued and reach " +
            "the task when it is back; carry on with the work.\n" + SessionBriefing.HostedRunLine(machine)
            + record.Map(r => $"\nThe task as it last sent it:\n{r}").GetValueOrDefault("")));

    static JsonNode? HookJson(IReadOnlyList<string> args)
    {
        var at = args.ToList().IndexOf("--json");
        if (at < 0 || at + 1 >= args.Count) return null;
        try { return JsonNode.Parse(args[at + 1]); }
        catch (JsonException) { return null; }
    }
}

// THE CLIENT'S MEMORY OF WHAT IT APPLIED (part B, review V6): per server, the last outbox seq applied, and the ids of the
// calls it ran, live or replayed. Kept in applied.json and written after every entry, so neither a crash between two
// entries nor a restart before the server's next batch applies anything twice: an entry at or below the seq is skipped,
// and so is one whose call ran live already (a call that timed out on the server, which queued it, while this PC was in
// fact running it). Ran ids are kept a week, far past any outage the server keeps entries for.
public sealed record HostedApplied(ImmutableDictionary<Guid, long> LastSeq, ImmutableDictionary<Guid, DateTimeOffset> Ran)
{
    public static readonly TimeSpan KeepRan = TimeSpan.FromDays(7);
    public static readonly HostedApplied Empty = new(ImmutableDictionary<Guid, long>.Empty, ImmutableDictionary<Guid, DateTimeOffset>.Empty);

    public long SeqOf(Guid server) => LastSeq.TryGetValue(server, out var seq) ? seq : 0;
    public HostedApplied WithSeq(Guid server, long seq) => this with { LastSeq = LastSeq.SetItem(server, Math.Max(seq, SeqOf(server))) };
    public bool HasRun(Guid call) => Ran.ContainsKey(call);
    public HostedApplied WithRun(Guid call, DateTimeOffset at) => this with { Ran = Ran.SetItem(call, at) };
    public HostedApplied Pruned(DateTimeOffset now) => this with { Ran = Ran.RemoveRange(Ran.Where(r => r.Value < now - KeepRan).Select(r => r.Key)) };
}
