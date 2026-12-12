using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// The keep-warm seal's key (Deskbar-reports #63, KeepWarmSeal): written once, read back by the next run, so a session
// briefed before a restart still sees its seal on the next round. Through KeyFrom and Of(id, key), never UseKeyFile: the
// process-wide key must not change under the briefing tests running beside this one.
public sealed class KeepWarmSealTests
{
    [Fact]
    public void The_key_file_keeps_a_seal_across_runs()
    {
        var folder = Path.Combine(Path.GetTempPath(), "deskbar-seal-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(folder, KeepWarmSeal.FileName);
        var task = Guid.NewGuid();
        try
        {
            var first = KeepWarmSeal.Of(task, KeepWarmSeal.KeyFrom(path));
            Assert.Equal(32, File.ReadAllBytes(path).Length);

            // A new run reads the same file: the same seal.
            Assert.Equal(first, KeepWarmSeal.Of(task, KeepWarmSeal.KeyFrom(path)));

            // A file that is not a key is replaced, and the seal changes with it.
            File.WriteAllBytes(path, [1, 2, 3]);
            Assert.NotEqual(first, KeepWarmSeal.Of(task, KeepWarmSeal.KeyFrom(path)));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
