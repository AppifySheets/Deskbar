using System.Collections.Concurrent;
using System.IO;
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
    // The client's list of paired servers (PairingList), one entry per server it may dial
    // (docs/superpowers/specs/2026-12-12-server-first-placement-design.md, "Several servers").
    public const string Pairings = "link-pairings";
    // The one pairing a client kept before it could pair with several servers. PairingList.From reads it into the list
    // once, saves the list and deletes it, so a PC paired by an older Deskbar stays paired. Nothing writes it any more.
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

// What the client remembers about one server after pairing. Fingerprint is base64 of the server
// certificate's hash; ClientKey is base64 of the secret the server issued at pairing. The client keeps a
// list of these (PairingList), one per server.
public sealed record Pairing(string Endpoint, string Fingerprint, string ClientKey, Guid ServerId, string ServerMachine);

// The client's paired servers, in the order they were first paired. Stored as one JSON blob under
// SecretNames.Pairings. A server is identified by its ServerId (its machine id, the same one its Welcome
// carries), so pairing the same machine again replaces its entry instead of adding a second one.
public sealed record PairingList(IReadOnlyList<Pairing> Items)
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static readonly PairingList Empty = new([]);

    // The stored list. When there is none yet but the single pairing an older Deskbar kept is there, that one is
    // read into a one-entry list, the list is saved and the old blob deleted (in that order, so a failed save leaves
    // the old blob to be read again next time rather than losing the pairing). Missing or unreadable reads as
    // empty: the person just pairs again. A store that throws (a file another program holds) lets it through, so
    // the caller can show the problem and try again; an empty answer would silently unpair this PC.
    public static PairingList From(ISecretStore s) =>
        s.Load(SecretNames.Pairings).Match(Read, () => Migrate(s));

    static PairingList Migrate(ISecretStore s) =>
        s.Load(SecretNames.Pairing).Match(
            old =>
            {
                var list = ReadOne(old).Match(p => new PairingList([p]), () => Empty);
                list.SaveTo(s).Tap(() => s.Delete(SecretNames.Pairing));
                return list;
            },
            () => Empty);

    static PairingList Read(byte[] bytes)
    {
        try
        {
            // A JSON null inside the list, or an entry missing its fields, would reach the link as a null or a
            // half pairing; such entries are left out, the rest kept.
            return JsonSerializer.Deserialize<PairingList>(bytes, Json) is { Items: not null } list
                ? new PairingList(list.Items.Where(Usable).ToList())
                : Empty;
        }
        catch (Exception e) when (e is JsonException or ArgumentException or NotSupportedException) { return Empty; }
    }

    static Maybe<Pairing> ReadOne(byte[] bytes)
    {
        try { return JsonSerializer.Deserialize<Pairing>(bytes, Json) is { } p && Usable(p) ? p : Maybe<Pairing>.None; }
        catch (Exception e) when (e is JsonException or ArgumentException or NotSupportedException) { return Maybe<Pairing>.None; }
    }

    static bool Usable(Pairing? p) =>
        p is { Endpoint: not null, Fingerprint: not null, ClientKey: not null, ServerMachine: not null };

    public Result SaveTo(ISecretStore s) =>
        s.Save(SecretNames.Pairings, JsonSerializer.SerializeToUtf8Bytes(this, Json));

    // The list with this pairing in it, in place of every entry it supersedes (Supersedes): the first of them keeps its
    // position, so the order the person sees does not jump, and the rest go. With none, it is added at the end.
    public PairingList With(Pairing pairing)
    {
        var first = Items.ToList().FindIndex(p => Supersedes(pairing, p));
        return first < 0
            ? new PairingList([.. Items, pairing])
            : new PairingList(Items.Select((p, i) => (Pairing: p, Index: i))
                .Where(x => x.Index == first || !Supersedes(pairing, x.Pairing))
                .Select(x => x.Index == first ? pairing : x.Pairing)
                .ToList());
    }

    // A new pairing takes the place of an entry for the same server (its id), and of one at the same address: a server
    // whose Deskbar was reset comes back with a new machine id on the old endpoint, and its old entry could only ever be
    // refused (a dead row in Manage, its hosted sessions never swept). Addresses compare in any case.
    public static bool Supersedes(Pairing pairing, Pairing old) =>
        old.ServerId == pairing.ServerId || string.Equals(old.Endpoint, pairing.Endpoint, StringComparison.OrdinalIgnoreCase);

    // The list without the server of this id. Removing one that is not there is fine: the wanted end state holds.
    public PairingList Without(Guid serverId) =>
        new(Items.Where(p => p.ServerId != serverId).ToList());

    // The list without this exact pairing: the same server id AND the same client key. What a LinkClient removes for its
    // own pairing, so a client that has meanwhile been replaced by a new pairing of the same server (a new key) cannot
    // remove its successor's entry.
    public PairingList Without(Pairing pairing) =>
        new(Items.Where(p => !(p.ServerId == pairing.ServerId && p.ClientKey == pairing.ClientKey)).ToList());

    // The list without the server of this machine name (any case). A name that matches no entry, or several (two
    // servers whose machines share a name), changes nothing and says so; RemoteLinkHost picks by id instead.
    public Result<PairingList> WithoutMachine(string machine) =>
        Items.Where(p => string.Equals(p.ServerMachine, machine, StringComparison.OrdinalIgnoreCase)).ToList() switch
        {
            [var one] => Without(one.ServerId),
            [] => Result.Failure<PairingList>($"This PC is not paired with {machine}."),
            _ => Result.Failure<PairingList>($"More than one paired server is called {machine}."),
        };
}

// The pairings on disk, shared by every LinkClient of one host. Each change is a read, a change and a write under
// one lock, so two clients that pair or unpair at the same moment cannot write over each other's entry.
public sealed class PairingStore(ISecretStore secrets)
{
    readonly object gate = new();

    // Can throw when the store does (see PairingList.From).
    public PairingList Read()
    {
        lock (gate) return PairingList.From(secrets);
    }

    // Never throws for a store that cannot be read or written now (DpapiSecretStore lets a sharing violation or a denied
    // file through): Unpair and Pair answer a Result, from a click or the pipe, and a throw there would escape it.
    public Result Change(Func<PairingList, PairingList> change)
    {
        try
        {
            lock (gate) return change(PairingList.From(secrets)).SaveTo(secrets);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Result.Failure($"Could not change the stored pairings: {e.Message}");
        }
    }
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
