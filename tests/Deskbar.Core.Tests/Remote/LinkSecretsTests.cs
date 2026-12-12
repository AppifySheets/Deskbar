using System.Text;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// What the link keeps between runs: the list of pairings (client side) and the hashed client keys (server side).
public class LinkSecretsTests
{
    static readonly byte[] K1 = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    static readonly byte[] K2 = Enumerable.Range(100, 32).Select(i => (byte)i).ToArray();
    static readonly DateTimeOffset At = new(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);

    static Pairing Paired(string machine, Guid? id = null, string endpoint = "100.64.0.1:47821") =>
        new(endpoint, Convert.ToBase64String(K1), Convert.ToBase64String(K2), id ?? Guid.NewGuid(), machine);

    static readonly System.Text.Json.JsonSerializerOptions Web = new(System.Text.Json.JsonSerializerDefaults.Web);

    [Fact]
    public void The_pairings_survive_the_store_in_their_order()
    {
        var store = new MemorySecretStore();
        var original = new PairingList([Paired("BIGBOX"), Paired("LINUXBOX")]);
        Assert.True(original.SaveTo(store).IsSuccess);
        Assert.Equal(original.Items, PairingList.From(store).Items);
    }

    [Fact] public void No_pairings_read_as_empty() => Assert.Empty(PairingList.From(new MemorySecretStore()).Items);

    [Fact]
    public void An_unreadable_list_reads_as_empty()
    {
        var store = new MemorySecretStore();
        store.Save(SecretNames.Pairings, Encoding.UTF8.GetBytes("not json"));
        Assert.Empty(PairingList.From(store).Items);
    }

    // A PC paired by a Deskbar from before several servers stays paired: its one pairing becomes the list, and the old
    // blob goes, so it is read only once.
    [Fact]
    public void The_single_pairing_of_an_older_Deskbar_moves_into_the_list()
    {
        var store = new MemorySecretStore();
        var old = Paired("BIGBOX");
        store.Save(SecretNames.Pairing, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(old, Web));

        Assert.Equal([old], PairingList.From(store).Items);
        Assert.True(store.Load(SecretNames.Pairing).HasNoValue);
        Assert.True(store.Load(SecretNames.Pairings).HasValue);
        Assert.Equal([old], PairingList.From(store).Items);
    }

    [Fact]
    public void An_unreadable_old_pairing_moves_in_as_an_empty_list_and_goes()
    {
        var store = new MemorySecretStore();
        store.Save(SecretNames.Pairing, Encoding.UTF8.GetBytes("not json"));

        Assert.Empty(PairingList.From(store).Items);
        Assert.True(store.Load(SecretNames.Pairing).HasNoValue);
    }

    // Once the list exists the old blob is not looked at: it can only be a leftover.
    [Fact]
    public void The_list_wins_over_an_old_pairing()
    {
        var store = new MemorySecretStore();
        var listed = Paired("LISTED");
        new PairingList([listed]).SaveTo(store);
        store.Save(SecretNames.Pairing, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(Paired("OLD"), Web));

        Assert.Equal([listed], PairingList.From(store).Items);
    }

    [Fact]
    public void With_adds_a_new_server_at_the_end()
    {
        // Two servers at two addresses: a pairing at an address already listed replaces that entry (a reset server).
        var a = Paired("A");
        var b = Paired("B", endpoint: "100.64.0.2:47821");
        Assert.Equal([a, b], PairingList.Empty.With(a).With(b).Items);
    }

    // Pairing the same machine again (same server id) replaces its entry where it was, instead of adding a second.
    [Fact]
    public void With_replaces_the_same_server_in_place()
    {
        var id = Guid.NewGuid();
        var a = Paired("A", id);
        var b = Paired("B");
        var again = Paired("A", id, "100.64.0.9:47821");

        Assert.Equal([again, b], new PairingList([a, b]).With(again).Items);
    }

    // A reset server comes back with a new machine id on its old address: its old entry, which could only be refused,
    // gives way to the new pairing, in its place.
    [Fact]
    public void With_replaces_an_entry_at_the_same_address()
    {
        var old = Paired("A", endpoint: "100.64.0.1:47821");
        var b = Paired("B", endpoint: "100.64.0.2:47821");
        var reset = Paired("A", endpoint: "100.64.0.1:47821");

        Assert.Equal([reset, b], new PairingList([old, b]).With(reset).Items);
    }

    // A client removes only its exact pairing: a newer pairing of the same server (a new key) stays.
    [Fact]
    public void Without_a_pairing_keeps_a_newer_pairing_of_the_same_server()
    {
        var id = Guid.NewGuid();
        var older = Paired("A", id);
        var newer = older with { ClientKey = Convert.ToBase64String(K1) };

        Assert.Equal([newer], new PairingList([newer]).Without(older).Items);
        Assert.Empty(new PairingList([newer]).Without(newer).Items);
    }

    // The store's read or write failing (a file another program holds) is a failure, never a throw.
    [Fact]
    public void A_change_the_store_cannot_make_is_a_failure()
    {
        var store = new PairingStore(new ThrowingStore());
        Assert.True(store.Change(list => list.With(Paired("A"))).IsFailure);
    }

    sealed class ThrowingStore : ISecretStore
    {
        public CSharpFunctionalExtensions.Result Save(string name, byte[] bytes) => throw new IOException("in use");
        public CSharpFunctionalExtensions.Maybe<byte[]> Load(string name) => throw new IOException("in use");
        public CSharpFunctionalExtensions.Result Delete(string name) => throw new IOException("in use");
    }

    [Fact]
    public void Without_removes_by_id_and_ignores_an_unknown_one()
    {
        var a = Paired("A");
        var b = Paired("B");
        var list = new PairingList([a, b]);

        Assert.Equal([b], list.Without(a.ServerId).Items);
        Assert.Equal([a, b], list.Without(Guid.NewGuid()).Items);
    }

    [Fact]
    public void WithoutMachine_matches_any_case_and_refuses_unknown_or_shared_names()
    {
        var a = Paired("BigBox");
        var b = Paired("Other");
        var twin = Paired("OTHER");

        Assert.Equal([b], new PairingList([a, b]).WithoutMachine("bigbox").Value.Items);
        Assert.True(new PairingList([a, b]).WithoutMachine("nobody").IsFailure);
        Assert.True(new PairingList([a, b, twin]).WithoutMachine("other").IsFailure);
    }

    // Two clients of one host change the list one after another through the store; neither loses the other's entry.
    [Fact]
    public void Changes_through_one_store_keep_each_others_entries()
    {
        var store = new PairingStore(new MemorySecretStore());
        var a = Paired("A");
        var b = Paired("B");

        Assert.True(store.Change(list => list.With(a)).IsSuccess);
        Assert.True(store.Change(list => list.With(b)).IsSuccess);
        Assert.True(store.Change(list => list.Without(a.ServerId)).IsSuccess);

        Assert.Equal([b], store.Read().Items);
    }

    static ServerLink Linked(string machine) => new(Guid.NewGuid(), machine, new LinkStatus(LinkState.Connected));

    [Fact]
    public void Unpair_with_no_name_takes_the_only_server()
    {
        var only = Linked("BIGBOX");
        Assert.Equal(only, ServerLinks.ToUnpair([only], "").Value.Value);
    }

    [Fact]
    public void Unpair_with_no_name_and_no_server_has_nothing_to_do() =>
        Assert.True(ServerLinks.ToUnpair([], "").Value.HasNoValue);

    [Fact]
    public void Unpair_with_no_name_and_several_servers_names_them()
    {
        var chosen = ServerLinks.ToUnpair([Linked("BIGBOX"), Linked("LINUXBOX")], " ");
        Assert.True(chosen.IsFailure);
        Assert.Contains("BIGBOX, LINUXBOX", chosen.Error);
    }

    [Fact]
    public void Unpair_by_name_matches_any_case_and_by_id_matches_the_id()
    {
        var a = Linked("BigBox");
        var b = Linked("LinuxBox");
        Assert.Equal(b, ServerLinks.ToUnpair([a, b], "linuxbox").Value.Value);
        Assert.Equal(a, ServerLinks.ToUnpair([a, b], a.Id.ToString()).Value.Value);
    }

    [Fact]
    public void Unpair_of_an_unknown_server_fails_and_says_which_there_are()
    {
        var unknown = ServerLinks.ToUnpair([Linked("BIGBOX")], "NOBODY");
        Assert.True(unknown.IsFailure);
        Assert.Contains("BIGBOX", unknown.Error);
        Assert.True(ServerLinks.ToUnpair([Linked("BIGBOX")], Guid.NewGuid().ToString()).IsFailure);
    }

    [Fact]
    public void Unpair_of_a_name_two_servers_share_asks_for_the_id() =>
        Assert.True(ServerLinks.ToUnpair([Linked("TWIN"), Linked("twin")], "twin").IsFailure);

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
