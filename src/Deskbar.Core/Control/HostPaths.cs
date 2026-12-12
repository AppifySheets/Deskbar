namespace Deskbar.Core.Control;

// THE PATH RULES OF THE MACHINE A SESSION RUNS ON (docs/superpowers/specs/2026-12-12-linux-session-host-design.md, "What
// each Windows-only piece becomes", Paths). Until the Linux host design every folder Deskbar compared was a Windows one,
// so FolderPath, HostedClones and RemoteHosting compared ignoring case and trimmed backslashes. That is right on Windows
// and wrong on a case-sensitive file system: on Linux /home/u/work/Repo and /home/u/work/repo are two folders, and a
// backslash is an ordinary character in a name. So the rules are one object per OS, handed to whatever compares folders:
//
//   * Windows: FolderPath.Normalise as it always was (short names expanded through `longPath`, / turned into \, Git
//     Bash's /c/... read as C:\..., the trailing separator dropped) and comparison ignoring case. Nothing changes for the
//     Windows app; its callers get the very same answers through this object.
//   * Posix: quotes and spaces around the whole dropped, the trailing / dropped (the root "/" kept), nothing else touched,
//     and comparison by ordinal. No short names exist there and \ is not a separator.
//
// What stays out of this: a path the CLIENT sends (HostedFolder.Relative) always comes from a Windows PC and is split on
// both separators by HostedClones.SafeRelative, whatever the server's OS; and turning a proxied call's folder back into the
// client's folder stays on the client, which knows both roots.
public sealed class HostPaths
{
    readonly Func<string?, string> normalise;

    HostPaths(string name, StringComparison comparison, char separator, Func<string?, string> normalise) =>
        (Name, Comparison, Separator, this.normalise) = (name, comparison, separator, normalise);

    /// <summary>"windows" or "posix", for traces and test names.</summary>
    public string Name { get; }

    /// <summary>How two folders are compared on this OS: ignoring case on Windows, ordinal elsewhere.</summary>
    public StringComparison Comparison { get; }

    /// <summary>The same rule as a comparer, for dictionaries and sorting.</summary>
    public StringComparer Comparer => StringComparer.FromComparison(Comparison);

    /// <summary>The separator this OS writes between folders.</summary>
    public char Separator { get; }

    /// <summary>
    /// Windows' rules, with <paramref name="longPath"/> to expand an 8.3 short name (GetLongPathNameW on the app's side;
    /// a test hands in a stand-in, and <c>p => p</c> takes every path as it is).
    /// </summary>
    public static HostPaths Windows(Func<string, string> longPath) =>
        new("windows", StringComparison.OrdinalIgnoreCase, '\\', raw => FolderPath.Normalise(raw, longPath));

    /// <summary>The rules of a case-sensitive Unix file system (the Linux host).</summary>
    public static HostPaths Posix { get; } = new("posix", StringComparison.Ordinal, '/', NormalisePosix);

    /// <summary>The rules of the OS this process runs on; <paramref name="longPath"/> is used only on Windows.</summary>
    public static HostPaths Current(Func<string, string> longPath) => OperatingSystem.IsWindows() ? Windows(longPath) : Posix;

    /// <summary>The one form a folder is kept and compared in on this OS; "" for nothing. The case is never changed.</summary>
    public string Normalise(string? raw) => normalise(raw);

    /// <summary>Whether two folders are the same one on this OS, each in any form Normalise reads.</summary>
    public bool Same(string? a, string? b) => string.Equals(Normalise(a), Normalise(b), Comparison);

    /// <summary>
    /// Whether two absolute paths on THIS machine name the same folder: both made full (".." and "." resolved by
    /// Path.GetFullPath), the trailing separator dropped, compared by this OS's rule. For folders the server made itself
    /// under its work root (HostedClones), where no short name or Git Bash form can occur.
    /// </summary>
    public bool SameFull(string a, string b) =>
        string.Equals(TrimEnd(Path.GetFullPath(a)), TrimEnd(Path.GetFullPath(b)), Comparison);

    // Windows trims both separators (it accepts either); Posix only its own, because \ can end a name there.
    string TrimEnd(string path) =>
        path.Length > 1 ? Separator == '\\' ? path.TrimEnd('\\', '/') : path.TrimEnd('/') : path;

    static string NormalisePosix(string? raw)
    {
        var text = (raw ?? "").Trim().Trim('"').Trim();
        return text.Length > 1 ? text.TrimEnd('/') is { Length: > 0 } trimmed ? trimmed : "/" : text;
    }
}
