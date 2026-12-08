using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Remote;

// Where the link keeps its secrets. Core only knows this interface; the App implements it with DPAPI
// (Windows) and tests and the Linux host use MemorySecretStore.
public interface ISecretStore
{
    Result Save(string name, byte[] bytes);
    Maybe<byte[]> Load(string name);
    Result Delete(string name);
}

// The names the link stores things under (the App maps each to a file under %APPDATA%\Deskbar\remote).
public static class SecretNames
{
    public const string ServerCertificate = "link-server-cert";
    public const string ClientKeys = "link-client-keys";
    public const string Pairing = "link-pairing";
}

// In-memory store. Thread-safe, and it copies bytes in and out so a caller that keeps its array
// cannot change what is stored.
public sealed class MemorySecretStore : ISecretStore
{
    readonly ConcurrentDictionary<string, byte[]> _items = new();

    public Result Save(string name, byte[] bytes)
    {
        _items[name] = (byte[])bytes.Clone();
        return Result.Success();
    }

    public Maybe<byte[]> Load(string name) =>
        _items.TryGetValue(name, out var bytes) ? Maybe.From((byte[])bytes.Clone()) : Maybe<byte[]>.None;

    // Deleting something that is not there is fine: the wanted end state already holds.
    public Result Delete(string name)
    {
        _items.TryRemove(name, out _);
        return Result.Success();
    }
}

// What the client remembers about its server after pairing. Fingerprint is base64 of the server
// certificate's hash; ClientKey is base64 of the secret the server issued at pairing.
public sealed record Pairing(string Endpoint, string Fingerprint, string ClientKey, Guid ServerId, string ServerMachine)
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // An unreadable blob counts as "not paired" rather than an error: the person just pairs again.
    public static Maybe<Pairing> From(ISecretStore s) =>
        s.Load(SecretNames.Pairing).Bind(Read);

    static Maybe<Pairing> Read(byte[] bytes)
    {
        try { return Maybe.From(JsonSerializer.Deserialize<Pairing>(bytes, Json)!); }
        catch (Exception e) when (e is JsonException or ArgumentException or NotSupportedException) { return Maybe<Pairing>.None; }
    }

    public Result SaveTo(ISecretStore s) =>
        s.Save(SecretNames.Pairing, JsonSerializer.SerializeToUtf8Bytes(this, Json));
}

// One paired client as the server knows it: only a hash of its key, never the key.
// LastSeen is when it last connected or was heard, kept here so the always-on server still knows
// after a restart (otherwise Manage would say the client "has not connected yet"). It is optional
// with a default so a record written before the field existed still loads, as never seen.
public sealed record PairedClient(string KeyHash, string Machine, DateTimeOffset PairedAt, DateTimeOffset? LastSeen = null);

// The server's list of paired clients. It holds a list so more than one can come later, but Pair
// keeps one for now.
public sealed record ClientKeys(IReadOnlyList<PairedClient> Clients)
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Missing or unreadable reads as empty: nobody is paired, so nobody gets in.
    public static ClientKeys From(ISecretStore s) =>
        s.Load(SecretNames.ClientKeys).Match(Read, () => new ClientKeys([]));

    static ClientKeys Read(byte[] bytes)
    {
        try { return JsonSerializer.Deserialize<ClientKeys>(bytes, Json) is { Clients: not null } k ? k : new ClientKeys([]); }
        catch (Exception e) when (e is JsonException or ArgumentException or NotSupportedException) { return new ClientKeys([]); }
    }

    public Result SaveTo(ISecretStore s) =>
        s.Save(SecretNames.ClientKeys, JsonSerializer.SerializeToUtf8Bytes(this, Json));

    // One client for now: a new pairing replaces whoever was paired before.
    public ClientKeys Pair(string machine, byte[] key, DateTimeOffset at) =>
        new([new PairedClient(Hash(key), machine, at)]);

    // Compares in fixed time so how long it takes does not tell a caller how many bytes matched.
    public Maybe<PairedClient> Find(byte[] key)
    {
        var wanted = SHA256.HashData(key);
        return Clients.FirstOrDefault(c => Matches(c.KeyHash, wanted)) is { } found ? found : Maybe<PairedClient>.None;
    }

    // The same list with the client of that key hash seen at a time. None when no client has that
    // hash (it was forgotten or replaced meanwhile), so the caller has nothing to write back and
    // cannot resurrect a deleted record.
    public Maybe<ClientKeys> Seen(string keyHash, DateTimeOffset at) =>
        Clients.Any(c => c.KeyHash == keyHash)
            ? new ClientKeys(Clients.Select(c => c.KeyHash == keyHash ? c with { LastSeen = at } : c).ToList())
            : Maybe<ClientKeys>.None;

    static string Hash(byte[] key) => Convert.ToBase64String(SHA256.HashData(key));

    static bool Matches(string storedHash, byte[] wanted)
    {
        try { return CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(storedHash), wanted); }
        catch (FormatException) { return false; }
    }
}
