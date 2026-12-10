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

// The names of optional abilities exchanged in Hello and Welcome. None yet: the hosted start of
// step 3 adds the first. A side sends a message that depends on a feature only when the other side
// listed it.
public static class LinkFeatures
{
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
