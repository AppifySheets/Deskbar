using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Remote;

// THE SERVER'S OPEN CALLS (remote sessions step 4, plan docs/superpowers/plans/2026-12-10-remote-sessions-step4.md, PR A).
//
// A hook or task command of a session this PC hosts is carried to the PC that owns its task (ProxyCall) and the session
// waits for that PC's answer (ProxyReply). The pipe cannot wait for it: it has one instance on purpose (ControlPipeServer),
// so a call held across the link would make every other session's hook miss its 500 ms connect. So the pipe answers at
// once with a ticket (ControlReply.Pending, "<ticket> <budget ms>") and the caller's own process asks `proxy-wait
// <ticket>` until the answer is in (ControlClient). This class is the tickets: each one is the call, the moment the server
// stops waiting for the client (its deadline), the answer the session gets then (its fallback), and the client's reply
// once that comes.
//
// A ticket may also be HELD: a hook that came during the seconds `claude --bg` was still launching in a folder, before the
// short id that identifies its session was known. It is not sent until that id is known and matches (Confirm), because
// the person may run a session of their own in the same clone, and a folder alone must never carry a session to a task.
//
// Thread-safe: the pipe handler polls from the pool, the UI thread opens, the link's receive loop replies. Every method
// takes the lock briefly and never waits inside it.
//
// Deadlines are this PC's own clock only (review of PR A, finding 1): the call carries its budget, not a moment, so a
// client whose clock runs ahead of this one's does not take every call for a late one.
public sealed class HostedCalls(Func<DateTimeOffset> now)
{
    // How long a ticket is kept after it resolved, so a poll that comes a little late still gets the answer.
    public static readonly TimeSpan KeepResolved = TimeSpan.FromMinutes(1);

    // How long the server waits for the client. A hook's reply is wanted within 5 s (ControlClient.HookReplyTimeout), so
    // 3 s leaves room for the polls; a task command waits as long as a slow PC needs, well inside a turn.
    public static readonly TimeSpan HookBudget = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan CommandBudget = TimeSpan.FromSeconds(20);

    // How long a held call waits for its launch to print the short id (review of PR A, finding 2). `claude --bg` returns
    // once the job is spawned, but the session's SessionStart can come first, and that is the hook the hold exists for.
    // Once confirmed, the call gets its own budget afresh; the caller learns the new one from the next poll.
    public static readonly TimeSpan HoldBudget = TimeSpan.FromSeconds(20);

    // Deadline: when this PC stops waiting (now + budget, or + HoldBudget while held). TimedOut: what the session gets when
    // the client did not answer in time; NotSent: what it gets when the call never went (a failed send, a held call that was
    // not the launched session's).
    // Expired is asked once, with the ticket's call as it stands then (Confirm may have given it another task), when the
    // ticket resolves without the client's answer: true when the call went over (it timed out), false when it never did
    // (a failed send). From part B it queues the call in the outbox, which is why it is a
    // function and not a fixed answer. NotOurs is for a held call that turned out not to be the launched session's.
    sealed record Ticket(ProxyCall Call, DateTimeOffset Deadline, Func<ProxyCall, bool, ControlReply> Expired, ControlReply NotOurs, string? HeldFolder,
        Maybe<ControlReply> Reply, DateTimeOffset? Resolved);

    readonly object gate = new();
    ImmutableDictionary<Guid, Ticket> tickets = ImmutableDictionary<Guid, Ticket>.Empty;

    /// <summary>
    /// A new ticket for `call`. `timedOut` is what the session gets when the client does not answer within the call's
    /// budget, `notSent` what it gets when the call never goes. `heldFolder`, when set, holds the call until Confirm names
    /// the session in that folder. Returns the pipe's answer for the session: Pending, with the ticket and the time left.
    /// </summary>
    public ControlReply Open(ProxyCall call, ControlReply timedOut, ControlReply notSent, string? heldFolder = null) =>
        Open(call, (_, sent) => sent ? timedOut : notSent, notSent, heldFolder);

    /// <summary>As above, with the answer for a call that resolves without the client's word worked out when it does.</summary>
    public ControlReply Open(ProxyCall call, Func<ProxyCall, bool, ControlReply> expired, ControlReply notOurs, string? heldFolder = null)
    {
        lock (gate)
        {
            Prune();
            var ticket = new Ticket(call, now() + (heldFolder is null ? call.Budget : HoldBudget), expired, notOurs, heldFolder,
                Maybe<ControlReply>.None, null);
            tickets = tickets.SetItem(call.Id, ticket);
            return Pending(ticket);
        }
    }

    // The pipe's answer that tells the caller to keep polling: "<ticket> <ms left>". Every poll says it again, so a caller
    // whose ticket got a later deadline (a held call confirmed) keeps polling until that one.
    ControlReply Pending(Ticket t) =>
        new(ControlReply.Pending, string.Create(CultureInfo.InvariantCulture,
            $"{t.Call.Id:N} {Math.Max(0, (long)(t.Deadline - now()).TotalMilliseconds)}"));

    /// <summary>The client's answer. False for a ticket that is unknown or already resolved (a late reply, which is dropped).</summary>
    public bool Replied(ProxyReply reply) => Resolve(reply).HasValue;

    /// <summary>
    /// The client's answer, as <see cref="Replied"/>, giving back the call it resolved; none for a ticket that is unknown or
    /// already resolved. The server reads the call's session and task off it to record the wake a Stop hook's answer names
    /// (ProxyReply.Wake, report Deskbar-reports #166), once, for the answer the session is handed.
    /// </summary>
    public Maybe<ProxyCall> Resolve(ProxyReply reply)
    {
        lock (gate)
        {
            if (!tickets.TryGetValue(reply.Id, out var t) || t.Resolved is not null) return Maybe<ProxyCall>.None;
            tickets = tickets.SetItem(reply.Id, t with { Reply = new ControlReply(reply.ExitCode, reply.Output), Resolved = now() });
            return t.Call;
        }
    }

    /// <summary>The call could not be sent: the session gets its not-sent answer at once instead of waiting out the budget.</summary>
    public void Failed(Guid id)
    {
        lock (gate)
            if (tickets.TryGetValue(id, out var t) && t.Resolved is null)
                tickets = tickets.SetItem(id, t with { Reply = t.Expired(t.Call, false), Resolved = now() });
    }

    /// <summary>
    /// The launch of task `taskId` in `folder` printed its short id: the calls held for that folder whose session id starts
    /// with it are released (returned in the order they came, for the caller to send), each with that task (two launches
    /// may share a folder, so the task it was held under is only a guess) and its own budget from now. The others stay
    /// held: they may be another launch's in the same folder, and Unconfirmed answers them once no launch is left there.
    /// </summary>
    public IReadOnlyList<ProxyCall> Confirm(string folder, string shortId, Guid taskId)
    {
        lock (gate)
        {
            var ours = HeldIn(folder).Where(t => t.Call.SessionId.StartsWith(shortId, StringComparison.OrdinalIgnoreCase))
                .Select(t => t with { Call = t.Call with { TaskId = taskId }, HeldFolder = null, Deadline = now() + t.Call.Budget })
                .ToList();
            tickets = tickets.SetItems(ours.Select(t => KeyValuePair.Create(t.Call.Id, t)));
            return ours.Select(t => t.Call).ToList();
        }
    }

    /// <summary>No launch is left in `folder`: the calls still held there were no launched session's, and get their not-sent answer.</summary>
    public void Unconfirmed(string folder)
    {
        lock (gate)
            tickets = tickets.SetItems(HeldIn(folder).Select(t => KeyValuePair.Create(t.Call.Id, NotSent(t))));
    }

    /// <summary>
    /// `proxy-wait <ticket>`: the client's reply once it came; the timed-out answer once the deadline passed without one;
    /// Pending while neither; and for a ticket this PC does not know (Deskbar restarted while the session waited, or a
    /// mistyped id) a definite answer, so the caller stops asking. The pipe sends a final one wrapped (Answer).
    /// </summary>
    public ControlReply Poll(string ticket)
    {
        if (!Guid.TryParse(ticket, out var id)) return Unknown;
        lock (gate)
        {
            Prune();
            if (!tickets.TryGetValue(id, out var t)) return Unknown;
            if (t.Resolved is not null) return t.Reply.GetValueOrDefault(t.NotOurs);
            if (now() < t.Deadline) return Pending(t);
            // A call still held at its deadline never went over and was never confirmed as the launched session's.
            var resolved = t.HeldFolder is null ? t with { Reply = t.Expired(t.Call, true), Resolved = now() } : NotSent(t);
            tickets = tickets.SetItem(id, resolved);
            return resolved.Reply.Value;
        }
    }

    // THE POLL'S FINAL ANSWER, WRAPPED (review of PR A, finding 5). A final answer can be any exit code, 1 included, and so
    // can a poll that broke on the way (a pipe read that failed, a reply timeout). The caller must not take the second for
    // the first and stop waiting while the call may still be applied. So the pipe answers a final one as exit 5 with the
    // answer encoded inside (ControlWire's reply line), and the caller treats every other answer to a poll, except Pending,
    // as "ask again".
    public const int Answered = 5;

    /// <summary>What `proxy-wait` sends: Pending as it is, a final answer wrapped (exit Answered).</summary>
    public static ControlReply ForPoll(ControlReply reply) =>
        reply.ExitCode == ControlReply.Pending ? reply : new ControlReply(Answered, ControlWire.EncodeReply(reply));

    /// <summary>How many tickets still wait (tests, trace).</summary>
    public int Waiting
    {
        get { lock (gate) return tickets.Values.Count(t => t.Resolved is null); }
    }

    public static readonly ControlReply Unknown = ControlReply.Fail(
        "Deskbar no longer knows this call (it restarted while the call waited). It may have reached the task on the other PC: " +
        "check with `task show` before repeating it.");

    List<Ticket> HeldIn(string folder) =>
        tickets.Values.Where(t => t.Resolved is null && t.HeldFolder is { } f && SameFolder(f, folder)).OrderBy(t => t.Deadline).ToList();

    Ticket NotSent(Ticket t) => t with { Reply = t.NotOurs, Resolved = now() };

    // Resolved tickets go KeepResolved after they resolved. A ticket that never resolved is resolved by the first Poll past
    // its deadline; one nobody polls (the caller died) is dropped KeepResolved past its deadline.
    void Prune()
    {
        var cut = now() - KeepResolved;
        tickets = tickets.RemoveRange(tickets.Values
            .Where(t => (t.Resolved ?? t.Deadline) < cut)
            .Select(t => t.Call.Id));
    }

    static bool SameFolder(string a, string b) =>
        string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
}

// What a hosted session is told when its call does not reach the PC that owns its task, and the size cut a call takes
// before it goes over the link. Its own class because PR B replaces the fallbacks with the outbox's answers.
public static class HostedCallFallback
{
    // A hook that cannot be carried gets the quiet answer every hosted hook got in step 3: no briefing, no nudge.
    public static readonly ControlReply Quiet = new(ControlReply.Ok, "");

    /// <summary>The link is down or the client cannot take calls: the call certainly did not reach the task.</summary>
    public static ControlReply NotSent(bool hook, string machine) =>
        hook ? Quiet : ControlReply.Fail(
            $"{machine}, the PC that owns this task, is not connected, so this command did not reach the task. Try it again later.");

    /// <summary>The call went over but no answer came in time: it may still be applied there.</summary>
    public static ControlReply TimedOut(bool hook, string machine) =>
        hook ? Quiet : ControlReply.Fail(
            $"{machine}, the PC that owns this task, did not answer in time. The command may still reach the task there: " +
            "check with `task show` before repeating it.");

    // THE LINK'S FRAME LIMIT (LinkWire.MaxFrame, 1 MB: a bigger frame ends the connection). A hook's JSON can come near it:
    // a PostToolUse carries the tool's whole output, a Stop the last reply, a prompt whatever was pasted. Past CutAbove, every
    // string in the hook JSON longer than CutStringsTo is cut to that with a marker; the handlers on the client read short
    // fields (ids, the event name, a command line), never the long ones whole. A call still over SendLimit is not sent.
    public const int CutAbove = 512 * 1024;
    public const int CutStringsTo = 32 * 1024;
    public const int SendLimit = 900 * 1024;
    public const string CutMarker = " […cut: the rest stayed on the server]";

    /// <summary>The call as it may go over the link: as it is, with its hook JSON cut, or None when even cut it is too big.</summary>
    public static Maybe<ProxyCall> Sized(ProxyCall call)
    {
        if (LinkJson.Write(call).Length <= CutAbove) return call;
        var cut = call with { Args = call.Args.Select((word, i) => i > 0 && call.Args[i - 1] == "--json" ? CutJson(word) : word).ToValueList() };
        return LinkJson.Write(cut).Length <= SendLimit ? cut : Maybe<ProxyCall>.None;
    }

    static string CutJson(string json) => CutJson(json, CutStringsTo);

    // AN ANSWER TOO BIG FOR THE LINK (Deskbar task 09d9e800, 2026-12-13). The other way round has the same 1 MB frame: the
    // client's ProxyReply carries a command's whole output back. `task list` prints every open task with its whole thread,
    // which on a long-used board is several MB, so a hosted session's `task list` (the one every session runs to look for a
    // duplicate before it starts) went out as one frame the server refused. The server then cut the link, which took every
    // other hosted session's calls with it, and the session that asked was told "the PC that owns the tasks is away": it
    // never saw the list, so a duplicate started on another PC ran on. The client now measures the answer first (in UTF-8
    // bytes, as the frame limit counts) and sends one over SendLimit as a short failure that names a smaller ask.
    /// <summary>
    /// The reply as it may go back over the link: as it is when it fits within <see cref="SendLimit"/>, else a failure in its
    /// place naming the size and, for `task list`, the brief form that fits.
    /// </summary>
    public static ProxyReply Fitted(ProxyReply reply, IReadOnlyList<string> args)
    {
        var bytes = System.Text.Encoding.UTF8.GetByteCount(LinkJson.Write(reply));
        if (bytes <= SendLimit) return reply;
        var list = args is [var verb, "list", ..] && verb.Equals("task", StringComparison.OrdinalIgnoreCase);
        var what = string.Join(' ', args.TakeWhile(a => !a.StartsWith("--json", StringComparison.Ordinal)).Take(3));
        return reply with
        {
            ExitCode = ControlReply.Failed,
            Output = $"The answer to `{what}` is {bytes / 1024} KB, more than the link between the two PCs carries "
                + $"({SendLimit / 1024} KB), so it was not sent; nothing was changed by it. "
                + (list
                    ? "Ask for the brief form instead: `task list --brief` (and `task list --closed --brief`), one short line per task; `task show <id>` gives one task in full."
                    : "Ask for less, one task at a time where the command allows it."),
        };
    }

    /// <summary>
    /// A hook's JSON with every string longer than <paramref name="to"/> cut to that with <see cref="CutMarker"/>; JSON that
    /// does not parse is cut whole. Also used for a relayed permission question (HostedQuestionSet), whose card then shows
    /// the marker where the text stops.
    /// </summary>
    public static string CutJson(string json, int to)
    {
        try
        {
            return JsonNode.Parse(json) is { } node ? Cut(node, to).ToJsonString() : json;
        }
        catch (JsonException)
        {
            return json.Length > to ? json[..to] : json;
        }
    }

    static JsonNode Cut(JsonNode node, int to)
    {
        switch (node)
        {
            case JsonObject o:
                o.Select(p => p.Key).ToList().ForEach(k => o[k] = o[k] is { } v ? Cut(v.DeepClone(), to) : null);
                return o;
            case JsonArray a:
                Enumerable.Range(0, a.Count).ToList().ForEach(i => a[i] = a[i] is { } v ? Cut(v.DeepClone(), to) : null);
                return a;
            case JsonValue v when v.TryGetValue<string>(out var s) && s.Length > to:
                return JsonValue.Create(s[..to] + CutMarker);
            default:
                return node;
        }
    }
}

// One call the pipe got that may be a hosted session's (RemoteControl's gate, TaskSessionCommands.Hosted): the session's
// id, the folder it came from (normalised, or null), the whole pipe arguments (verb first, the client's --caller-session
// already taken off), and whether it is a hook, which decides the budget and what the session gets when the call cannot
// be carried.
public sealed record HostedCaller(string SessionId, string? Folder, IReadOnlyList<string> Args, bool Hook)
{
    /// <summary>
    /// The job a cleared session's hook runs in (ClaudeHookEvent.ClearedJob), which is the short id the book still knows
    /// the session by (HostedBook.Cleared, Deskbar task 5d29f42c). None for every other call.
    /// </summary>
    public Maybe<string> ClearedJob { get; init; }
}

// A HOSTED CALL'S ARGUMENTS, MADE THIS PC'S (the client's side of step 4). The call carries the server's folders: the
// session's `--from` and its hook JSON's `cwd` are the server's clone, and `transcript_path` a file only the server has.
// The client's handlers look folders up (the workspace to blink, the repo's latest task, the manager's folder), so they
// get the task session's folder on this PC instead; and the transcript is dropped, so nothing here reads a server path
// that may happen to exist on this PC too (the transcript mirror is step 6).
public static class HostedCallArgs
{
    /// <summary>The arguments with every server folder replaced by <paramref name="folder"/> (dropped when it is empty).</summary>
    public static IReadOnlyList<string> Translate(IReadOnlyList<string> args, string folder)
    {
        var result = new List<string>(args.Count);
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--from" && i + 1 < args.Count)
            {
                if (folder.Length > 0) result.AddRange(["--from", folder]);
                i++;
            }
            else if (args[i] == "--json" && i + 1 < args.Count)
            {
                result.AddRange(["--json", HookJson(args[i + 1], folder)]);
                i++;
            }
            else
                result.Add(args[i]);
        }
        return result;
    }

    /// <summary>The server's folder a call came from: the value of its last `--from` (`task` puts the caller's there, last), or "".</summary>
    public static string ServerFolder(IReadOnlyList<string> args) =>
        Enumerable.Range(0, Math.Max(0, args.Count - 1)).Where(i => args[i] == "--from").Select(i => args[i + 1]).LastOrDefault() ?? "";

    // THE ANSWER'S FOLDER, MADE THE SERVER'S AGAIN (Deskbar task 54972e42). The arguments go one way (Translate above); the
    // answer to `task show` or `task join` comes back with every session's folder as this PC knows it. A session on a server
    // read its own entry there, E:\repos\TaskSpaces on the PC that keeps the task list, and handed the user a block starting
    // `cd /e/repos/TaskSpaces` for the Run button. But Run on a hosted session's ask executes on the server (RemoteRuns,
    // HostedCommandRuns), where the clone was on D: and there was no E: drive at all. So in the answer the CALLING session's
    // own entry names its folder on the machine it runs on, the `--from` its call carried. Only its own: the other sessions'
    // entries stay as this PC knows them, since the caller cannot tell where on some other machine they ran.
    /// <summary>
    /// <paramref name="output"/> with the folder of <paramref name="sessionId"/>'s entries in its `sessions` replaced by
    /// <paramref name="serverFolder"/>; the output unchanged when it is no JSON object with such an entry, or the folder is empty.
    /// </summary>
    public static string ReplyForServer(string output, string sessionId, string serverFolder)
    {
        if (serverFolder.Length == 0 || !output.TrimStart().StartsWith('{')) return output;
        try
        {
            if (JsonNode.Parse(output) is not JsonObject reply || reply["sessions"] is not JsonArray sessions) return output;
            var own = sessions.OfType<JsonObject>()
                .Where(s => s["id"] is JsonValue id && id.TryGetValue<string>(out var value) && value == sessionId && s.ContainsKey("folder"))
                // Only its hosted entries: a session moved here from the client with `task restart --on` keeps its older
                // entry of the client under the same id, and that one did run in the client's folder.
                .Where(s => s["hosted"] is not JsonValue hosted || !hosted.TryGetValue<bool>(out var onServer) || onServer)
                .ToList();
            if (own.Count == 0) return output;
            own.ForEach(s => s["folder"] = serverFolder);
            // Written back as RemoteControl writes it, indented, with the line end the answer had.
            return reply.ToJsonString(Indented) + (output.EndsWith('\n') ? "\n" : "");
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        {
            // Every hosted answer passes through here, hooks included: one this cannot read goes back as it was, never
            // lost (an exception would leave the session waiting out its budget for a command that did run).
            return output;
        }
    }

    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    static string HookJson(string json, string folder)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject hook) return json;
            if (folder.Length > 0) hook["cwd"] = folder;
            else hook.Remove("cwd");
            hook.Select(p => p.Key).Where(k => k.EndsWith("transcript_path", StringComparison.Ordinal)).ToList()
                .ForEach(k => hook.Remove(k));
            return hook.ToJsonString();
        }
        catch (JsonException)
        {
            return json;
        }
    }
}
