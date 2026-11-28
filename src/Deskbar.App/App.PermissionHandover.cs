using System.IO;
using System.Security.Cryptography;
using System.Text;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE PERMISSION CARDS OUTLIVE A RESTART (task 760a75f5; the design and its boundary are in Core's PermissionHandover).
//
// Two halves. A copy that is restarting (RestartInto, InstallUpdate: both set restarting just before ExitApp) hands the
// desk's questions to a file in the state folder, protected for the current user by Windows' DPAPI, before the keeper's
// Dispose releases what is left (nothing, by then). The next copy reads and deletes that file at its start, where the
// sweep used to stand, and puts the questions back before the pipe serves, so the hook scripts that kept reading their
// slots through the restart get their cards back. Every other exit (the tray's Exit, a sign-out) releases as before.
public partial class App
{
    // Set by the restart paths just before ExitApp, so ExitApp hands the permission questions over instead of releasing
    // them (HandOverPermissions).
    bool restarting;

    static string PermissionHandoverPath => Path.Combine(AppPaths.NewStateDir, PermissionHandover.FileName);

    // The exit half: the questions written for the next copy, when this copy is restarting and holds any. A failure to
    // write leaves the slots to the next copy's sweep, which is how every restart behaved before.
    void HandOverPermissions()
    {
        if (!restarting) return;
        var entries = PermissionDesk.HandOver();
        if (entries.Count == 0) return;
        var written = CSharpFunctionalExtensions.Result.Try(() =>
        {
            var text = PermissionHandover.Write(entries, DateTimeOffset.UtcNow);
            File.WriteAllBytes(PermissionHandoverPath, ProtectedData.Protect(Encoding.UTF8.GetBytes(text), null, DataProtectionScope.CurrentUser));
        }, e => e.GetType().Name);
        // The count only: nothing of a question reaches the trace (RemoteControl.Permission's header).
        ClickTrace.Write(written.IsSuccess ? $"permission handover: {entries.Count} question(s) written for the next copy"
            : $"permission handover: not written ({written.Error}); the next copy sweeps the slots");
    }

    // The start half: the file read and deleted at once (whatever it holds, it is never read twice), and its questions
    // put back; then every other slot swept (PermissionDesk.Resume). No file, or one that does not read, sweeps as before.
    void ResumePermissions()
    {
        var text = CSharpFunctionalExtensions.Result.Try(() =>
        {
            if (!File.Exists(PermissionHandoverPath)) return "";
            var bytes = File.ReadAllBytes(PermissionHandoverPath);
            File.Delete(PermissionHandoverPath);
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser));
        }).GetValueOrDefault("");
        var back = PermissionDesk.Resume(text.Length > 0 ? PermissionHandover.Read(text, DateTimeOffset.UtcNow) : []);
        if (text.Length > 0) ClickTrace.Write($"permission handover: {back} question(s) put back");
    }
}
