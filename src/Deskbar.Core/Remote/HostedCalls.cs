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
public sealed class HostedCalls(Func<DateTimeOffset> now)
{
    // How long a ticket is kept after it resolved, so a poll that comes a little late still gets the answer.
    public static readonly TimeSpan KeepResolved = TimeSpan.FromMinutes(1);

    // How long the server waits for the client. A hook's reply is wanted within 5 s (ControlClient.HookReplyTimeout), so
    // 3 s leaves room for the polls; a task command waits as long as a slow PC needs, well inside a turn.
    public static readonly TimeSpan HookBudget = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan CommandBudget = TimeSpan.FromSeconds(20);

    sealed record Ticket(ProxyCall Call, ControlReply Fallback, string? HeldFolder, Maybe<ControlReply> Reply, DateTimeOffset? Resolved);

    readonly object gate = new();
    ImmutableDictionary<Guid, Ticket> tickets = ImmutableDictionary<Guid, Ticket>.Empty;

    /// <summary>
    /// A new ticket for `call`. `fallback` is what the session gets when the client does not answer by the call's deadline.
    /// `heldFolder`, when set, holds the call until Confirm names the session in that folder. Returns the pipe's answer
    /// for the session: Pending, with the ticket and the budget.
    /// </summary>
    public ControlReply Open(ProxyCall call, ControlReply fallback, string? heldFolder = null)
    {
        lock (gate)
        {
            Prune();
            tickets = tickets.SetItem(call.Id, new Ticket(call, fallback, heldFolder, Maybe<ControlReply>.None, null));
        }
        return Pending(call);
    }

    /// <summary>The pipe's answer that tells the caller to poll: "<ticket> <budget in ms>".</summary>
    public ControlReply Pending(ProxyCall call) =>
        new(ControlReply.Pending, string.Create(CultureInfo.InvariantCulture,
            $"{call.Id:N} {Math.Max(0, (long)(call.Deadline - now()).TotalMilliseconds)}"));

    /// <summary>The client's answer. False for a ticket that is unknown or already resolved (a late reply, which is dropped).</summary>
    public bool Replied(ProxyReply reply)
    {
        lock (gate)
        {
            if (!tickets.TryGetValue(reply.Id, out var t) || t.Resolved is not null) return false;
            tickets = tickets.SetItem(reply.Id, t with { Reply = new ControlReply(reply.ExitCode, reply.Output), Resolved = now() });
            return true;
        }
    }

    /// <summary>The call could not be sent: the session gets its fallback at once instead of waiting out the budget.</summary>
    public void Failed(Guid id)
    {
        lock (gate)
            if (tickets.TryGetValue(id, out var t) && t.Resolved is null)
                tickets = tickets.SetItem(id, t with { Reply = t.Fallback, Resolved = now() });
    }

    /// <summary>
    /// The launch in `folder` printed its short id: the calls held for that folder whose session id starts with it are
    /// released (returned, for the caller to send), and the others, a different session in the same folder, get their
    /// fallback at once.
    /// </summary>
    public IReadOnlyList<ProxyCall> Confirm(string folder, string shortId)
    {
        lock (gate)
        {
            var held = tickets.Values.Where(t => t.Resolved is null && t.HeldFolder is { } f && SameFolder(f, folder)).ToList();
            var (ours, others) = (held.Where(t => t.Call.SessionId.StartsWith(shortId, StringComparison.OrdinalIgnoreCase)).ToList(),
                held.Where(t => !t.Call.SessionId.StartsWith(shortId, StringComparison.OrdinalIgnoreCase)).ToList());
            tickets = tickets
                .SetItems(ours.Select(t => KeyValuePair.Create(t.Call.Id, t with { HeldFolder = null })))
                .SetItems(others.Select(t => KeyValuePair.Create(t.Call.Id, t with { Reply = t.Fallback, Resolved = now() })));
            return ours.Select(t => t.Call).ToList();
        }
    }

    /// <summary>The launch in `folder` is over without a short id (it failed): its held calls get their fallback.</summary>
    public void Unconfirmed(string folder)
    {
        lock (gate)
            tickets = tickets.SetItems(tickets.Values
                .Where(t => t.Resolved is null && t.HeldFolder is { } f && SameFolder(f, folder))
                .Select(t => KeyValuePair.Create(t.Call.Id, t with { Reply = t.Fallback, Resolved = now() })));
    }

    /// <summary>
    /// `proxy-wait <ticket>`: the client's reply once it came; the fallback once the deadline passed without one; Pending
    /// while neither; and for a ticket this PC does not know (Deskbar restarted while the session waited, or a mistyped
    /// id) a definite answer, so the caller stops asking.
    /// </summary>
    public ControlReply Poll(string ticket)
    {
        if (!Guid.TryParse(ticket, out var id)) return Unknown;
        lock (gate)
        {
            Prune();
            if (!tickets.TryGetValue(id, out var t)) return Unknown;
            if (t.Resolved is not null) return t.Reply.GetValueOrDefault(t.Fallback);
            if (now() < t.Call.Deadline) return Pending(t.Call);
            tickets = tickets.SetItem(id, t with { Reply = t.Fallback, Resolved = now() });
            return t.Fallback;
        }
    }

    /// <summary>How many tickets still wait (tests, trace).</summary>
    public int Waiting
    {
        get { lock (gate) return tickets.Values.Count(t => t.Resolved is null); }
    }

    public static readonly ControlReply Unknown = ControlReply.Fail(
        "Deskbar no longer knows this call (it restarted while the call waited). It may have reached the task on the other PC: " +
        "check with `task show` before repeating it.");

    // Resolved tickets go KeepResolved after they resolved. A ticket that never resolved is resolved by the first Poll past
    // its deadline; one nobody polls (the caller died) is dropped KeepResolved past its deadline.
    void Prune()
    {
        var cut = now() - KeepResolved;
        tickets = tickets.RemoveRange(tickets.Values
            .Where(t => (t.Resolved ?? t.Call.Deadline) < cut)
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

    static string CutJson(string json)
    {
        try
        {
            return JsonNode.Parse(json) is { } node ? Cut(node).ToJsonString() : json;
        }
        catch (JsonException)
        {
            return json.Length > CutStringsTo ? json[..CutStringsTo] : json;
        }
    }

    static JsonNode Cut(JsonNode node)
    {
        switch (node)
        {
            case JsonObject o:
                o.Select(p => p.Key).ToList().ForEach(k => o[k] = o[k] is { } v ? Cut(v.DeepClone()) : null);
                return o;
            case JsonArray a:
                Enumerable.Range(0, a.Count).ToList().ForEach(i => a[i] = a[i] is { } v ? Cut(v.DeepClone()) : null);
                return a;
            case JsonValue v when v.TryGetValue<string>(out var s) && s.Length > CutStringsTo:
                return JsonValue.Create(s[..CutStringsTo] + CutMarker);
            default:
                return node;
        }
    }
}

// One call the pipe got that may be a hosted session's (RemoteControl's gate, TaskSessionCommands.Hosted): the session's
// id, the folder it came from (normalised, or null), the whole pipe arguments (verb first, the client's --caller-session
// already taken off), and whether it is a hook, which decides the budget and what the session gets when the call cannot
// be carried.
public sealed record HostedCaller(string SessionId, string? Folder, IReadOnlyList<string> Args, bool Hook);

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
