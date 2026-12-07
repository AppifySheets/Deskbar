using System.IO;
using System.Security.Cryptography;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;

namespace Deskbar.App.Remote;

// The remote link's secrets on this Windows account (docs/superpowers/specs/2026-12-07-remote-sessions-design.md).
// Each secret is one file, {folder}\{name}.bin, protected with DPAPI for the current user: the file is useless
// copied to another account or PC, and a person who can read the folder still reads only ciphertext.
// The App passes {AppPaths.NewStateDir}\remote as the folder; the names come from SecretNames.
public sealed class DpapiSecretStore(string folder) : ISecretStore
{
    string PathOf(string name) => Path.Combine(folder, $"{name}.bin");

    // Written to a sibling file first and then moved over the old one, so a crash mid-write leaves the previous
    // secret intact rather than a half-written one (which would read as "none" and lose a paired key).
    public Result Save(string name, byte[] bytes)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var target = PathOf(name);
            var temp = $"{target}.tmp";
            File.WriteAllBytes(temp, ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
            File.Move(temp, target, overwrite: true);
            return Result.Success();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return Result.Failure($"Could not save {name}: {e.Message}");
        }
    }

    // A missing file, or one that will not unprotect (damaged, or written by another account), is None: callers treat
    // that as "not paired" or "make a new certificate". Any other failure to READ (a sharing violation while an antivirus
    // scan or a backup holds the file, a permission error) is NOT None and is not caught here: it propagates as an
    // IOException or UnauthorizedAccessException. Reading it as None would make LinkServer replace a good certificate
    // with a new one, or read the paired client's keys as empty, and the paired client would be refused for good. The
    // callers cope with a throw: RemoteLinkHost shows a problem and tries again in 30 s, and a server's connection that
    // hits one ends alone (LinkServer.Serve catches everything per connection).
    public Maybe<byte[]> Load(string name)
    {
        try
        {
            return Maybe.From(ProtectedData.Unprotect(File.ReadAllBytes(PathOf(name)), null, DataProtectionScope.CurrentUser));
        }
        // Missing (also when removed between a look and the read, or the folder was never made) is plain None.
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or CryptographicException)
        {
            return Maybe<byte[]>.None;
        }
    }

    // Deleting something that is not there is fine: the wanted end state already holds.
    public Result Delete(string name)
    {
        try
        {
            File.Delete(PathOf(name));
            return Result.Success();
        }
        // File.Delete throws when the folder itself is missing (nothing was ever saved), which is also "not there".
        catch (DirectoryNotFoundException)
        {
            return Result.Success();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Result.Failure($"Could not delete {name}: {e.Message}");
        }
    }
}
