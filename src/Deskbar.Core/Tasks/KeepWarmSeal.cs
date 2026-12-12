using System.Security.Cryptography;
using System.Text;

namespace Deskbar.Core.Tasks;

// THE KEEP-WARM SEAL (Deskbar-reports #63). A keep-warm round tells a session to reply OK and NOT to go on with its work
// (SessionBriefing.KeepWarm). Its wording is fixed and public (this repository is open, and every transcript holds it), so
// text planted where a session reads it (a GitHub comment, a web page, a file in a repository it works in) could copy that
// wording and stop the session's work. The report asked for a marker a session can trust.
//
// The seal is that marker: eight hex digits of an HMAC-SHA256 over the task's id, keyed by a random secret that never
// leaves this PC. The session learns its seal from its briefing (SessionBriefing.Start, SealLine), which only Deskbar's
// SessionStart hook writes into its context, and every real keep-warm message carries it. Whoever plants text cannot know
// the seal without reading the session's own transcript, so a keep-warm message without the right seal is not Deskbar's.
//
// WHY A KEY ON DISK and not a random value per run: a session outlives Deskbar's restarts, and the seal it was told in a
// briefing an earlier run wrote must still match the next round's. WHY PER TASK and not per session: a round's resume can
// bring the conversation up under a new session id (KeepWarmDesk, the copy), and the task is what the briefing names.
//
// Hosted sessions (one this PC runs for a task on the paired PC) take their briefing from the paired PC, whose key
// differs; keep-warm leaves them out today (KeepWarm.Candidates, Value.Hosted: false). Whoever adds keep-warm for them
// (remote sessions step 5) must send the seal from the PC that wrote the briefing.
//
// The key file sits beside state.json (App wires it with UseKeyFile, so DESKBAR_APPDATA moves it too). With no file wired
// (tests, a probe) or one that cannot be read or written, the key is random for this process: the seal still works within
// the run, and a session briefed by an earlier run may then see a seal that differs, which only makes it skip one round.
public static class KeepWarmSeal
{
    /// <summary>The key file's name, beside state.json.</summary>
    public const string FileName = "keep-warm-seal.key";

    // What a seal starts with, so a session (and a person reading the transcript) sees it is one.
    const string Prefix = "kw-";

    const int KeyLength = 32;

    // Set once at start-up (UseKeyFile) before any briefing is written; read lazily so a test never touches the disk.
    static Lazy<byte[]> key = new(RandomKey);

    /// <summary>
    /// Keys every seal from the file at <paramref name="path"/>, creating it with a new random key when it is missing.
    /// Called once at start-up, before any session is briefed.
    /// </summary>
    public static void UseKeyFile(string path) => key = new Lazy<byte[]>(() => KeyFrom(path));

    /// <summary>The seal of a task: what its briefing names and every keep-warm message for it carries.</summary>
    public static string Of(Guid taskId) => Of(taskId, key.Value);

    // The seal under a given key; the tests use it with KeyFrom, so they never swap the process-wide key under a test
    // running beside them.
    internal static string Of(Guid taskId, byte[] withKey) =>
        Prefix + Convert.ToHexStringLower(HMACSHA256.HashData(withKey, Encoding.UTF8.GetBytes(taskId.ToString())))[..8];

    static byte[] RandomKey() => RandomNumberGenerator.GetBytes(KeyLength);

    // The key in the file, or a new one written there. A file of the wrong length is replaced (it was not ours, or it was
    // cut short); any IO failure falls back to a key for this run only (see the header).
    internal static byte[] KeyFrom(string path)
    {
        try
        {
            if (File.Exists(path) && File.ReadAllBytes(path) is { Length: KeyLength } stored) return stored;
            var fresh = RandomKey();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, fresh);
            return fresh;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return RandomKey();
        }
    }
}
