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
        entries = ReadEntries();
        var stored = DurableFile.Read(seqPath, text => long.Parse(text.Trim(), System.Globalization.CultureInfo.InvariantCulture), 1L, trace)
            .GetValueOrDefault(1L);
        // The larger of the two, so a seq file lost or older than the lines still never hands out a number twice.
        next = Math.Max(stored, entries.Count == 0 ? 1 : entries[^1].Seq + 1);
    }

    /// <summary>Whether entries wait for the client's acknowledgement. While they do, new calls queue behind them (V4).</summary>
    public bool Any
    {
        get { lock (gate) return entries.Count > 0; }
    }

    /// <summary>Appends a call; the entry is on disk when this returns. Its seq, or a failure when the disk refused it.</summary>
    public Result<long> Append(string kind, ProxyCall call)
    {
        lock (gate)
        {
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
                return Result.Failure<long>($"the outbox could not be written: {e.Message}");
            }
            entries = [.. entries, entry];
            next++;
            return entry.Seq;
        }
    }

    /// <summary>The client applied everything up to `seq`: those entries go, from memory and from the file.</summary>
    public void Acknowledged(long seq)
    {
        lock (gate)
        {
            if (!entries.Any(e => e.Seq <= seq)) return;
            entries = entries.Where(e => e.Seq > seq).ToList();
            try
            {
                DurableFile.Write(path, string.Concat(entries.Select(e => JsonSerializer.Serialize(e, Json) + "\n")));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The memory is right; the file still has the acknowledged lines, which the client skips by seq after a
                // restart. Traced, not failed.
                trace($"hosted outbox: {path} not trimmed: {e.Message}");
            }
        }
    }

    /// <summary>The entries after `seq`, in order, as many as fit one message (at least one when there is any).</summary>
    public IReadOnlyList<OutboxEntry> After(long seq)
    {
        lock (gate)
        {
            var batch = new List<OutboxEntry>();
            var bytes = 0;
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

    // The lines on disk; an unreadable line is traced and skipped (a torn last line from a crash mid-append).
    List<OutboxEntry> ReadEntries()
    {
        try
        {
            if (!File.Exists(path)) return [];
            return File.ReadAllLines(path)
                .Where(l => l.Trim().Length > 0)
                .Select(l =>
                {
                    try { return JsonSerializer.Deserialize<OutboxEntry>(l, Json); }
                    catch (JsonException e) { trace($"hosted outbox: a line of {path} not read: {e.Message}"); return null; }
                })
                .OfType<OutboxEntry>()
                .OrderBy(e => e.Seq)
                .ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            trace($"hosted outbox: {path} not read: {e.Message}");
            return [];
        }
    }
}

// WHAT A HOSTED SESSION IS TOLD WHILE ITS PC IS AWAY (step 4, PR B; the design's "While the link is down"). Replaces PR A's
// fallbacks for a client that keeps the outbox (LinkFeatures.HostedOutbox):
// - a command that changes the task, and a `gh pr create` or `gh issue create` (which attach to the task), is queued;
// - a Stop hook queues a stop-check: the client runs the Stop hook's checks on its return, and a nudge they would have
//   given becomes a comment on the task. The session itself stops the plain way now.
// - `task show`, `task list` and `task link` are answered from the task as the client last sent it (HostedTask);
// - SessionStart is answered with that task too, saying the PC is away;
// - every other hook (a prompt, a notification, the end) is answered quietly and kept nowhere: replayed hours later it
//   would stamp a prompt or a reply at the wrong time (review V13).
public static class HostedAway
{
    public enum Road { Queue, StopCheck, Read, Briefing, Quiet }

    static readonly string[] Reads = ["show", "list", "link"];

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
                "Stop" => Road.StopCheck,
                "PostToolUse" when ((string?)hook?["tool_input"]?["command"] ?? "") is var command
                    && (command.Contains("gh pr create", StringComparison.Ordinal) || command.Contains("gh issue create", StringComparison.Ordinal))
                    => Road.Queue,
                _ => Road.Quiet,
            };
        }
        if (args[0].Equals("task", StringComparison.OrdinalIgnoreCase))
            return args.Count > 1 && Reads.Contains(args[1], StringComparer.OrdinalIgnoreCase) ? Road.Read : Road.Queue;
        return Road.Queue;
    }

    /// <summary>The answer for a queued call: quiet for a hook, a plain "queued" for a command.</summary>
    public static ControlReply Queued(bool hook, string machine) =>
        hook ? HostedCallFallback.Quiet : new ControlReply(ControlReply.Ok,
            $"Queued for {machine}, the PC that owns this task: it is away now, and the command reaches the task when it is back. " +
            "Nothing more to do for it.");

    /// <summary>A read answered from the task as the client last sent it (none known: say so).</summary>
    public static ControlReply Read(IReadOnlyList<string> args, Guid taskId, Maybe<string> record, string machine)
    {
        var words = args.Skip(1).TakeWhile(w => !w.StartsWith("--", StringComparison.Ordinal)).ToList();
        if (words is ["link", var id] && Guid.TryParse(id, out var linked)) return new(ControlReply.Ok, TaskLink.Markdown(linked));
        // Another task than the session's own is not known here: only the session's task is sent over.
        if (words is ["show", var other] && !taskId.ToString("D").StartsWith(other.Trim(), StringComparison.OrdinalIgnoreCase))
            return ControlReply.Fail($"{machine}, the PC that owns the tasks, is away; only this session's own task is known here until it is back.");
        return record.HasValue
            ? new(ControlReply.Ok, $"{machine}, the PC that owns this task, is away; this is the task as it last sent it:\n{record.Value}")
            : ControlReply.Fail($"{machine}, the PC that owns this task, is away, and has not sent the task yet. Try again later.");
    }

    /// <summary>SessionStart while the PC is away: the hook's context, the task as last sent.</summary>
    public static ControlReply Briefing(Maybe<string> record, string machine) =>
        new(ControlReply.Ok, RemoteControl.MailContext("SessionStart",
            $"This session works for a task on {machine}, which is away now. Your `deskbar task` commands are queued and reach " +
            "the task when it is back; carry on with the work." + record.Map(r => $"\nThe task as it last sent it:\n{r}").GetValueOrDefault("")));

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
