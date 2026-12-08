using System.Text;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// What the link keeps between runs: the pairing (client side) and the hashed client keys (server side).
public class LinkSecretsTests
{
    static readonly byte[] K1 = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    static readonly byte[] K2 = Enumerable.Range(100, 32).Select(i => (byte)i).ToArray();
    static readonly DateTimeOffset At = new(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_pairing_survives_the_store()
    {
        var store = new MemorySecretStore();
        var original = new Pairing("100.64.0.1:47821", Convert.ToBase64String(K1), Convert.ToBase64String(K2), Guid.NewGuid(), "BIGBOX");
        Assert.True(original.SaveTo(store).IsSuccess);
        var read = Pairing.From(store);
        Assert.True(read.HasValue);
        Assert.Equal(original, read.Value);
    }

    [Fact] public void No_pairing_reads_as_none() => Assert.True(Pairing.From(new MemorySecretStore()).HasNoValue);

    [Fact]
    public void An_unreadable_pairing_reads_as_none()
    {
        var store = new MemorySecretStore();
        store.Save(SecretNames.Pairing, Encoding.UTF8.GetBytes("not json"));
        Assert.True(Pairing.From(store).HasNoValue);
    }

    [Fact]
    public void Pairing_a_second_client_replaces_the_first()
    {
        var keys = new ClientKeys([]).Pair("A", K1, At).Pair("B", K2, At);
        Assert.True(keys.Find(K1).HasNoValue);
        Assert.Equal("B", keys.Find(K2).Value.Machine);
    }

    [Fact]
    public void Client_keys_survive_the_store()
    {
        var store = new MemorySecretStore();
        var keys = new ClientKeys([]).Pair("A", K1, At);
        Assert.True(keys.SaveTo(store).IsSuccess);
        var read = ClientKeys.From(store);
        Assert.Equal("A", read.Find(K1).Value.Machine);
        Assert.Equal(At, read.Find(K1).Value.PairedAt);
    }

    // A record written before LastSeen existed still loads, as a client never seen.
    [Fact]
    public void A_client_record_without_last_seen_still_loads()
    {
        var store = new MemorySecretStore();
        var hash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(K1));
        store.Save(SecretNames.ClientKeys, Encoding.UTF8.GetBytes(
            $"{{\"clients\":[{{\"keyHash\":\"{hash}\",\"machine\":\"A\",\"pairedAt\":\"2026-12-07T12:00:00+00:00\"}}]}}"));

        var read = ClientKeys.From(store).Find(K1).Value;

        Assert.Equal("A", read.Machine);
        Assert.Null(read.LastSeen);
    }

    // Seen updates only the record of that key hash, survives the store, and gives nothing to write
    // for a hash that is no longer paired.
    [Fact]
    public void Last_seen_is_kept_with_the_client_record()
    {
        var store = new MemorySecretStore();
        var keys = new ClientKeys([]).Pair("A", K1, At);
        var seen = At.AddHours(3);

        Assert.True(keys.Seen(keys.Clients[0].KeyHash, seen).Value.SaveTo(store).IsSuccess);

        Assert.Equal(seen, ClientKeys.From(store).Find(K1).Value.LastSeen);
        Assert.True(keys.Seen("no such hash", seen).HasNoValue);
    }

    [Fact]
    public void Missing_or_unreadable_client_keys_read_as_empty()
    {
        var store = new MemorySecretStore();
        Assert.Empty(ClientKeys.From(store).Clients);
        store.Save(SecretNames.ClientKeys, [1, 2, 3]);
        Assert.Empty(ClientKeys.From(store).Clients);
    }

    [Fact]
    public void Only_the_hash_of_a_key_is_stored()
    {
        var store = new MemorySecretStore();
        new ClientKeys([]).Pair("A", K1, At).SaveTo(store);
        var text = Encoding.UTF8.GetString(store.Load(SecretNames.ClientKeys).Value);
        Assert.DoesNotContain(Convert.ToBase64String(K1), text);
    }

    [Fact]
    public void The_memory_store_copies_bytes_in_and_out()
    {
        var store = new MemorySecretStore();
        var bytes = new byte[] { 1, 2, 3 };
        store.Save("x", bytes);
        bytes[0] = 9;
        var read = store.Load("x").Value;
        Assert.Equal(1, read[0]);
        read[1] = 9;
        Assert.Equal(2, store.Load("x").Value[1]);
    }

    [Fact]
    public void Delete_removes_a_secret_and_is_fine_when_missing()
    {
        var store = new MemorySecretStore();
        store.Save("x", [1]);
        Assert.True(store.Delete("x").IsSuccess);
        Assert.True(store.Load("x").HasNoValue);
        Assert.True(store.Delete("x").IsSuccess);
    }
}
