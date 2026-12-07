using System.IO;
using Deskbar.App.Remote;

namespace Deskbar.Windows.Tests.Remote;

// The link's secrets on disk (docs/superpowers/specs/2026-12-07-remote-sessions-design.md). Each test uses its own
// scratch folder under the temp folder and removes it.
public sealed class DpapiSecretStoreTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), $"deskbar-dpapi-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
    }

    [Fact]
    public void A_secret_round_trips_and_is_not_plain_on_disk()
    {
        var store = new DpapiSecretStore(folder);
        var secret = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

        Assert.True(store.Save("x", secret).IsSuccess);

        Assert.Equal(secret, store.Load("x").Value);
        var onDisk = File.ReadAllBytes(Path.Combine(folder, "x.bin"));
        Assert.False(onDisk.AsSpan().IndexOf(secret) >= 0);
    }

    [Fact]
    public void A_damaged_file_reads_as_none()
    {
        var store = new DpapiSecretStore(folder);
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "x.bin"), [1, 2, 3, 4, 5]);

        Assert.True(store.Load("x").HasNoValue);
    }

    [Fact]
    public void A_missing_secret_reads_as_none_and_deleting_it_is_fine()
    {
        var store = new DpapiSecretStore(folder);

        Assert.True(store.Load("nothing").HasNoValue);
        Assert.True(store.Delete("nothing").IsSuccess);
    }

    [Fact]
    public void A_deleted_secret_is_gone()
    {
        var store = new DpapiSecretStore(folder);
        store.Save("x", [1, 2, 3]);

        Assert.True(store.Delete("x").IsSuccess);

        Assert.True(store.Load("x").HasNoValue);
    }
}
