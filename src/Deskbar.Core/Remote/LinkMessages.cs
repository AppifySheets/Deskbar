using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Remote;

// Constants both ends of the link agree on. A version mismatch refuses the link (see Refused).
public static class LinkProtocol
{
    public const int Version = 1;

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
// Proof is base64 of HMAC-SHA256(key: normalized code, data: the certificate fingerprint the client saw).
public sealed record PairRequest(int Protocol, string Proof, string Machine, string AppVersion) : LinkMessage;

// Server to client, pairing accepted. ClientKey is base64 of 32 random bytes the client keeps for later Hellos.
public sealed record PairGranted(Guid ServerId, string Machine, string AppVersion, string ClientKey) : LinkMessage;

// Client to server on every later connection, authenticated by the key from PairGranted.
public sealed record Hello(int Protocol, string ClientKey, string Machine, string AppVersion) : LinkMessage;

// Server to client, Hello accepted.
public sealed record Welcome(Guid ServerId, string Machine, string AppVersion) : LinkMessage;

// Either direction, the link is turned down. Reason is one of:
// protocol, key, code, expired, locked, used, busy.
public sealed record Refused(string Reason, int Protocol, string Machine) : LinkMessage;

// Heartbeat, sent every 20 s by both sides while connected.
public sealed record Ping(DateTimeOffset At) : LinkMessage;

// JSON in and out. Read never throws: a bad frame from the other PC is an expected situation.
public static class LinkJson
{
    static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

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
}
