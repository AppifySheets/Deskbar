using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Remote;

// Constants both ends of the link agree on. A version mismatch refuses the link (see Refused).
public static class LinkProtocol
{
    // 2 since step 3 of remote sessions: the link carries app messages after Welcome, a reader
    // skips message types it does not know, and Hello/Welcome name the features each side has.
    // Later steps add messages and features without another bump; 1 could only ping.
    public const int Version = 2;

    // The only path the server upgrades; anything else is not a Deskbar client.
    public const string Path = "/deskbar-link";
}

// Everything the two PCs say to each other over the WebSocket, one JSON text frame per message.
// The "type" property names the record, so the reader knows which one to build.
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(PairRequest), "pair")]
[JsonDerivedType(typeof(PairGranted), "paired")]
[JsonDerivedType(typeof(Hello), "hello")]
[JsonDerivedType(typeof(Welcome), "welcome")]
[JsonDerivedType(typeof(Refused), "refused")]
[JsonDerivedType(typeof(Ping), "ping")]
[JsonDerivedType(typeof(StartHosted), "start-hosted")]
[JsonDerivedType(typeof(HostedRows), "hosted-rows")]
[JsonDerivedType(typeof(ProxyCall), "proxy-call")]
[JsonDerivedType(typeof(ProxyReply), "proxy-reply")]
[JsonDerivedType(typeof(HostedTask), "hosted-task")]
[JsonDerivedType(typeof(OutboxFrom), "outbox-from")]
[JsonDerivedType(typeof(OutboxEntries), "outbox-entries")]
public abstract record LinkMessage;

// Client to server, first contact: proves the pairing code without sending it.
// Nonce is base64 of 16 random bytes the client drew for this one attempt; Proof is base64 of
// PairingProof.Client (the code over "client", the certificate fingerprint the client saw and Nonce).
public sealed record PairRequest(int Protocol, string Proof, string Nonce, string Machine, string AppVersion) : LinkMessage;

// Server to client, pairing accepted. ClientKey is base64 of 32 random bytes the client keeps for later Hellos.
// ServerProof is base64 of PairingProof.Server: the code over "server", the server's fingerprint, the
// client's Nonce and every other field of this grant. The client checks it before it stores anything,
// so a machine that answers the dial without knowing the code cannot get itself pinned.
public sealed record PairGranted(Guid ServerId, string Machine, string AppVersion, string ClientKey, string ServerProof) : LinkMessage;

// Client to server on every later connection, authenticated by the key from PairGranted.
// Features: what this client can do beyond the protocol (LinkFeatures), so a newer side can tell
// what an older one understands without a protocol bump. An init property, not a constructor
// parameter, so a message without it still reads (as none).
public sealed record Hello(int Protocol, string ClientKey, string Machine, string AppVersion) : LinkMessage
{
    public ValueList<string> Features { get; init; } = [];
}

// Server to client, Hello accepted. Features as in Hello, for the server.
public sealed record Welcome(Guid ServerId, string Machine, string AppVersion) : LinkMessage
{
    public ValueList<string> Features { get; init; } = [];
}

// Either direction, the link is turned down. Reason is one of:
// protocol, key, code, expired, locked, used, busy, message (the first message was unreadable or
// not one that may come first), store (the server could not save the new client key).
public sealed record Refused(string Reason, int Protocol, string Machine) : LinkMessage;

// Heartbeat, sent every 20 s by both sides while connected.
public sealed record Ping(DateTimeOffset At) : LinkMessage;

// ---- hosted sessions (remote sessions step 3, plan PR B) ----

// Where a task's folder is, said so the server can find or make its own clone: the path under the
// client's root folder for repos (null when the folder is outside it), the repo's origin URL, and
// for a worktree folder the name of the branch on origin it tracks (null for the main checkout,
// which starts on the default branch).
public sealed record HostedFolder(string? Relative, string Origin, string? Branch);

// Client to server: run this task's session there. Idempotent by TaskId: the client sends it again
// until a HostedRows row for the task comes back, and the server answers a repeat for a start it
// already has by changing nothing. Arguments are the `claude` arguments the client built
// (ClaudeStart.Arguments), Briefing the SessionStart briefing, TaskRecord the task as `task show`
// prints it; the last two are carried now so step 4 needs no new message.
public sealed record StartHosted(Guid TaskId, string Title, HostedFolder Folder, ValueList<string> Arguments, string Briefing, string TaskRecord)
    : LinkMessage;

// One hosted session as the server knows it. State is one of HostedState. ShortId once `claude --bg`
// printed it, SessionId once `claude agents` listed it. Problem says why a start was refused or failed.
// Since: when the state last changed.
public sealed record HostedRow(Guid TaskId, string State, string? ShortId, string? SessionId, bool Busy, string? Problem, DateTimeOffset Since);

// Server to client after every poll of `claude agents`: every hosted session the server has a record
// of, ended and refused ones included, so the client can tell "ended" from "not sent".
public sealed record HostedRows(ValueList<HostedRow> Rows) : LinkMessage;

// ---- the hosted session's calls (remote sessions step 4, plan PR A) ----

// Server to client: a hook call or a task command that a hosted session made on the server, for the client to run
// against its own task as if it had come in on its own pipe. Id names the call, so the reply can find its ticket and a
// repeat of the same call (PR B's outbox) is answered without running twice. TaskId is the client's task the session
// was started for; SessionId is Claude's session id, the same on both machines. Args are the pipe arguments as the
// session's own Deskbar got them (the client translates the server's folders to its own). BudgetMs: how long the server
// waits for the answer before it answers the session itself; the client drops a call it could not start within that
// long of receiving it (its answer would go nowhere, and the session was told the command may have to be checked). A
// length of time, never a moment: the two PCs' clocks need not agree (review of PR A, finding 1).
public sealed record ProxyCall(Guid Id, Guid TaskId, string SessionId, ValueList<string> Args, long BudgetMs) : LinkMessage
{
    [JsonIgnore] public TimeSpan Budget => TimeSpan.FromMilliseconds(BudgetMs);
}

// Client to server: what running a ProxyCall answered, exit code and output as the pipe would have returned them.
public sealed record ProxyReply(Guid Id, int ExitCode, string Output) : LinkMessage;

// ---- the PC asleep (remote sessions step 4, plan PR B) ----

// Client to server: the task a hosted session works for, as `task show` prints it here, sent whenever it changes and
// again after every reconnect. The server keeps the last one, and answers the session's reads from it while this PC is
// away (HostedAway).
public sealed record HostedTask(Guid TaskId, string Record) : LinkMessage;

// Client to server: "I have applied every outbox entry up to AfterSeq; send me the ones after it." Sent after each
// Welcome and after each batch it applied. The server drops the acknowledged entries and sends the rest.
public sealed record OutboxFrom(long AfterSeq) : LinkMessage;

// One call a hosted session made while this PC could not take it, kept by the server in order. Kind is one of
// OutboxKind (only a call to run as it is, so far).
public sealed record OutboxEntry(long Seq, string Kind, ProxyCall Call, DateTimeOffset At);

// One kind so far; the field is on the wire so a later kind (a dialog's answer, say) needs no new message.
public static class OutboxKind
{
    public const string Call = "call";
}

// Server to client: outbox entries in seq order, a batch at a time (HostedOutbox.Batch keeps a message well under the
// link's frame limit).
public sealed record OutboxEntries(ValueList<OutboxEntry> Entries) : LinkMessage;

public static class HostedState
{
    public const string Starting = "starting";
    public const string Running = "running";
    public const string Ended = "ended";
    public const string Refused = "refused";
}

// The names of optional abilities exchanged in Hello and Welcome. A side sends a message that
// depends on a feature only when the other side listed it.
public static class LinkFeatures
{
    // The server takes StartHosted and sends HostedRows. Listed only while its role is on.
    public const string HostedStart = "hosted-start";

    // The client runs ProxyCall and answers ProxyReply (step 4). Listed by the client; the server proxies a hosted
    // session's calls only to a client that listed it, and answers them itself otherwise.
    public const string HostedProxy = "hosted-proxy";

    // The client keeps the server's outbox: it sends HostedTask and OutboxFrom and applies OutboxEntries (step 4, PR B).
    // Without it the server answers a hosted session's calls that cannot go as PR A did, queueing nothing.
    public const string HostedOutbox = "hosted-outbox";
}

// JSON in and out. Read never throws: a bad frame from the other PC is an expected situation.
public static class LinkJson
{
    // The two Respect* switches make the reader as strict as the records: every constructor
    // parameter must be present (RespectRequiredConstructorParameters) and a non-nullable string
    // may not be null (RespectNullableAnnotations). Without them {"type":"hello"} read as a
    // successful Hello full of nulls, and a hostile frame got past the reader into code that
    // assumes the fields are there. Now it is the same "unreadable message" failure as garbage.
    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    // Serialized as the base type so the "type" discriminator is written, and written first.
    public static string Write(LinkMessage m) => JsonSerializer.Serialize<LinkMessage>(m, Options);

    // Bad JSON, an unknown "type" (NotSupportedException) and a literal null all become the same failure.
    public static Result<LinkMessage> Read(string json)
    {
        try
        {
            return Maybe.From(JsonSerializer.Deserialize<LinkMessage>(json, Options))
                .ToResult("unreadable message");
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentNullException)
        {
            return Result.Failure<LinkMessage>("unreadable message");
        }
    }

    // Like Read, but a well-formed message of a type this build does not know is not a failure: it
    // is None, and the conversation skips it. That is what lets a newer peer add messages without
    // breaking an older one. Garbage, a known type with missing fields, and a frame that is not an
    // object with a string "type" stay failures, which end the conversation as before.
    public static Result<Maybe<LinkMessage>> ReadAny(string json) =>
        TypeOf(json) is { HasValue: true } type && !Known.Contains(type.Value)
            ? Result.Success(Maybe<LinkMessage>.None)
            : Read(json).Map(Maybe.From);

    // Every "type" this build can read, from the JsonDerivedType attributes on LinkMessage, so a
    // message added there is known here without a second list to keep in step.
    static readonly IReadOnlySet<string> Known = typeof(LinkMessage)
        .GetCustomAttributes(typeof(JsonDerivedTypeAttribute), false)
        .Cast<JsonDerivedTypeAttribute>()
        .Select(a => a.TypeDiscriminator as string)
        .OfType<string>()
        .ToHashSet(StringComparer.Ordinal);

    // The "type" of a JSON object, or None when the frame is not an object with a string "type".
    static Maybe<string> TypeOf(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("type", out var t)
                && t.ValueKind == JsonValueKind.String
                ? Maybe.From(t.GetString()!)
                : Maybe<string>.None;
        }
        catch (Exception e) when (e is JsonException or ArgumentNullException)
        {
            return Maybe<string>.None;
        }
    }

    // The "protocol" number of a frame, read without building the message. The server looks at it
    // before anything else: a peer on another protocol may send messages that no longer parse here,
    // and it should still be told "protocol" (which the person can act on) instead of "unreadable".
    // None when the frame is not a JSON object or carries no whole-number "protocol".
    public static Maybe<int> PeekProtocol(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("protocol", out var p)
                && p.ValueKind == JsonValueKind.Number
                && p.TryGetInt32(out var n)
                ? Maybe.From(n)
                : Maybe<int>.None;
        }
        catch (Exception e) when (e is JsonException or ArgumentNullException)
        {
            return Maybe<int>.None;
        }
    }
}
