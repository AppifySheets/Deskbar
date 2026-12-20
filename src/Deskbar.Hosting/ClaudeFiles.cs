using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Deskbar.Hosting;

// READING AND REPLACING CLAUDE CODE'S OWN FILES WHILE IT RUNS (Deskbar task 876c2b47). Petre's screenshot: "Could not
// switch to <account>: Access to the path is denied." The switch writes .credentials.json and .claude.json the safe way,
// new text beside the file and then moved over it, and .NET's File.Move(overwrite) is refused whenever ANY process has the
// target open at that instant. Measured 2026-12-20 on .NET 10: with a reader holding the file open, File.Move over it
// fails with UnauthorizedAccessException "Access to the path is denied" (0x80070005) whatever share flags the reader used,
// FILE_SHARE_DELETE included. Every running Claude session reads .claude.json all the time, and Deskbar's own usage poll
// reads both files, so the switch lost that race now and then, and the retry around it never ran: the exception escaped
// the loop on its first try.
//
// THE FIX HAS TWO HALVES, both measured the same day:
//   * Replace renames with POSIX semantics (SetFileInformationByHandle, FileRenameInfoEx with REPLACE_IF_EXISTS and
//     POSIX_SEMANTICS, Windows 10 1809 and later on NTFS). That rename goes through while a reader holds the file open
//     with FILE_SHARE_DELETE, which is how Node (so Claude Code) opens files: the reader goes on seeing the old text, the
//     next open sees the new. A reader that did NOT share delete still refuses it (ERROR_SHARING_VIOLATION), so
//     Read below shares delete, and Replace tries again a few times a moment apart for anyone else (an
//     antivirus scan, say). Where POSIX semantics are not offered (FAT, an old Windows) it falls back to File.Move.
//   * Read opens with FILE_SHARE_READ | DELETE, so Deskbar's own reads of these files never block Claude Code's replace,
//     nor this one (File.ReadAllText shares read only). Never FILE_SHARE_WRITE: a program writing the file in place holds
//     it for writing, and a read that went through then could see it truncated and empty, which ClaudeTrust.Parse takes
//     for an empty object; the write after it would wipe every project and trust entry (review of the branch). Refused,
//     the read throws an IOException, which every caller already retries or skips.
//
// A failure that outlasts the retries names the file, so the box says which one was held.
public static class ClaudeFiles
{
    /// <summary>
    /// The text of <paramref name="path"/>, or null when it does not exist, read sharing read and delete so that a
    /// concurrent replace (Claude Code's or Deskbar's) is never refused because of this read. Throws an IOException while
    /// another program has the file open for writing.
    /// </summary>
    public static string? Read(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        // Gone between the check and the open: Claude Code replaces these files by moving a new one over them.
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    // How long Replace keeps trying a file another program holds open: about a second in all, so a menu click that waits
    // on it is not noticeably slower, and a reader's open-read-close (milliseconds) is long over.
    static readonly IReadOnlyList<int> Waits = [50, 100, 150, 200, 250, 300];

    /// <summary>
    /// Puts <paramref name="text"/> in <paramref name="path"/> in one step: written beside it, then renamed over it, so a
    /// reader sees the old file or the new one and never half of one. Tries again for about a second while another program
    /// holds the file; then throws an IOException naming the file.
    /// </summary>
    public static void Replace(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var beside = $"{path}.deskbar-{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(beside, text);
            Exception? last = null;
            for (var attempt = 0; attempt <= Waits.Count; attempt++)
            {
                if (attempt > 0) Thread.Sleep(Waits[attempt - 1]);
                last = TryRename(beside, path);
                if (last is null) return;
            }
            throw new IOException($"{Path.GetFileName(path)} is held open by another program and could not be replaced ({last!.Message})", last);
        }
        finally
        {
            if (File.Exists(beside)) File.Delete(beside);
        }
    }

    // One rename: null when it went through, else why not (a hold that may pass). Anything else throws at once.
    static Exception? TryRename(string from, string to)
    {
        // Off Windows (a Linux server, Deskbar.Hosting's other home) rename(2) already replaces a file others hold open.
        if (OperatingSystem.IsWindows())
        {
            var posix = PosixRename(from, to);
            if (posix == 0) return null;
            if (posix is ErrorSharingViolation or ErrorAccessDenied or ErrorLockViolation) return new Win32Exception(posix);
        }
        // POSIX semantics not offered on this volume or Windows: the plain move, which needs nobody holding the target.
        try
        {
            File.Move(from, to, overwrite: true);
            return null;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return e;
        }
    }

    const int ErrorAccessDenied = 5, ErrorSharingViolation = 32, ErrorLockViolation = 33;
    const uint Delete = 0x00010000, Synchronize = 0x00100000;
    const uint ReplaceIfExists = 0x1, PosixSemantics = 0x2;
    const int FileRenameInfoEx = 22;

    // The Win32 error of a POSIX-semantics rename of `from` onto `to`, 0 on success.
    static int PosixRename(string from, string to)
    {
        using var handle = CreateFileW(from, Delete | Synchronize, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero);
        if (handle.IsInvalid) return Marshal.GetLastWin32Error();
        // FILE_RENAME_INFO: DWORD Flags, then HANDLE RootDirectory at pointer alignment, DWORD FileNameLength, WCHAR FileName[].
        var name = Encoding.Unicode.GetBytes(Path.GetFullPath(to));
        var nameAt = 2 * IntPtr.Size + 4;
        var info = new byte[nameAt + name.Length + 2];
        BitConverter.GetBytes(ReplaceIfExists | PosixSemantics).CopyTo(info, 0);
        BitConverter.GetBytes(name.Length).CopyTo(info, 2 * IntPtr.Size);
        name.CopyTo(info, nameAt);
        return SetFileInformationByHandle(handle, FileRenameInfoEx, info, info.Length) ? 0 : Marshal.GetLastWin32Error();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, byte[] info, int size);
}
