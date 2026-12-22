using System.Text.Json;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE CARDS ON SHOW, HANDED FROM A RESTARTING DESKBAR TO THE COPY THAT FOLLOWS IT (task 760a75f5, "no question in chat").
//
// A permission question lives in the desk's memory only (PermissionDesk), so until now every start of Deskbar swept the
// slots left by the copy before it, and every hook script still waiting ended printing nothing. On 2026-11-28 that was
// eight times in one afternoon (12:35 to 14:50, mostly updates): a session's multiple-choice dialog asked at 12:10 had
// no card on its task's page by 14:52, and could only be answered in the session's terminal. A restart is not the end
// of a question; the script is still there, still reading its slot.
//
// So a copy that is RESTARTING into the same state folder (Restart Deskbar, an update it installs; App sets that before
// its exit, and not for a test build's restart into a release, which reads another folder) takes its questions off the desk without deleting their slots (PermissionDesk.HandOver) and
// writes them to a file for the next copy; the next copy reads and deletes the file at its start, before the pipe
// serves, and puts back every question whose slot is still there (PermissionDesk.Resume), then sweeps the rest as before.
// A user's Exit, a sign-out and the setting turned off still release every question: nothing comes after them to read
// a click, and a script left waiting on a Deskbar that does not come back would wait a day for nothing.
//
// WHAT THE FILE HOLDS, AND THE BOUNDARY. Each question's slot, its code, the hook's JSON as Claude Code sent it, when it
// arrived and until when it is offered, and how it is watched (Listed, the transcript mark). The code is what makes an
// answer file count (PermissionDesk's header), so the file is protected for the current user by Windows (DPAPI, in App,
// which owns the file) and lives for seconds: written at the exit, read and deleted at the next start, and refused
// when it is older than MaxAge. Learning a code from it takes a process of the same user that decrypts the user's DPAPI
// data, which is the standing PermissionDesk already names as beyond its defence (one that can read another process's
// memory or environment can learn the code from the hook script itself).
//
// A PLANTED FILE GAINS NOTHING. Resume takes an entry only for a slot folder that exists in the box with no answer in it
// and a well-formed code, and a script acts only on an answer carrying ITS OWN code (PermissionAnswer.LineFor). An entry
// naming a real script's slot with any other code is a card whose click that script ignores; an entry with a slot and
// code of the planter's own making answers only the planter's own folder, which no hook reads.
public static class PermissionHandover
{
    /// <summary>The file's name in the state folder.</summary>
    public const string FileName = "permission-handover.bin";

    /// <summary>
    /// How old a handover may be when the next copy reads it. An update or a restart starts the next copy within seconds;
    /// a file older than this was left by a copy whose successor never read it (an older build, say), and its questions'
    /// scripts are long gone or about to be swept.
    /// </summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(3);

    /// <summary>
    /// One question as handed over. <c>Mark*</c> are the transcript mark's parts, null when there was none. <c>Manager</c>:
    /// the manager session's question (task 1e8c8b98), which only the manager's page draws; a file from before it reads false.
    /// <c>RelayId</c>: a hosted session's question this PC relays to the paired client (PermissionDesk.Pending.RelayId), so
    /// a restart of the server puts it back relayed; a file from before it reads null, a question kept on this PC.
    /// </summary>
    public sealed record Entry(string Slot, string Code, string Hook, DateTimeOffset Arrived, DateTimeOffset Until, bool Listed,
        string? MarkPath = null, long MarkLength = 0, string? MarkAsking = null, bool Manager = false, Guid? RelayId = null,
        string? MarkCall = null)
    {
        /// <summary>The question as it was on the desk, read again from the hook's JSON; none when that does not read.</summary>
        public Maybe<PermissionDesk.Pending> ToPending() =>
            PermissionRequest.Parse(Hook).AsMaybe().Map(request => new PermissionDesk.Pending(Slot, request, Arrived, Until, Listed,
                MarkPath is { Length: > 0 } path ? new TranscriptMark(path, MarkLength, Maybe.From(MarkAsking), Maybe.From(MarkCall)) : null, Manager, RelayId));

        /// <summary>
        /// A question on the desk as an entry; none for a request not read from a hook (nothing to read again), and none for
        /// a client's copy of a server's question (PermissionDesk.Pending.Host): it has no slot here, and the server's next
        /// set brings it back.
        /// </summary>
        public static Maybe<Entry> Of(PermissionDesk.Pending pending, string code) =>
            pending.Request.Hook is { Length: > 0 } hook && pending.Host is null
                ? new Entry(pending.Slot, code, hook, pending.Arrived, pending.Until, pending.Listed,
                    pending.Mark?.Path, pending.Mark?.Length ?? 0, pending.Mark?.Asking.GetValueOrDefault(), pending.Manager, pending.RelayId,
                    pending.Mark?.Call.GetValueOrDefault())
                : Maybe<Entry>.None;
    }

    // The file's text: when it was written, so the reader can refuse an old one, and the entries.
    sealed record Document(DateTimeOffset Written, IReadOnlyList<Entry> Entries);

    /// <summary>The entries as the file's text, stamped with <paramref name="written"/>.</summary>
    public static string Write(IReadOnlyList<Entry> entries, DateTimeOffset written) =>
        JsonSerializer.Serialize(new Document(written, entries));

    /// <summary>
    /// The entries of a handover's text, or none at all when the text does not read or was written more than
    /// <see cref="MaxAge"/> before <paramref name="now"/> (or after it: a clock that went back proves nothing).
    /// </summary>
    public static IReadOnlyList<Entry> Read(string text, DateTimeOffset now) =>
        Result.Try(() => JsonSerializer.Deserialize<Document>(text))
            .Map(d => d is { Entries: not null } && now - d.Written >= TimeSpan.Zero && now - d.Written <= MaxAge
                ? d.Entries.Where(e => e is { Slot: not null, Code: not null, Hook: not null }).ToList()
                : [])
            .GetValueOrDefault([]);
}
