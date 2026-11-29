using System.Text.Json;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHAT KEEP-WARM REMEMBERS ACROSS A RESTART (task c7626c04, review of the branch). Deskbar restarts with every release, and
// keep-warm's bookkeeping lived in memory only, which a restart turned into three faults:
//   * the five-hour budget began afresh, so a burst of restarts could spend it several times over;
//   * a session's rounds since its ask were forgotten, so its cost limit (one reload) began afresh too, and a missed
//     session was kept warm again;
//   * a session resumed for a round that was under way was left running, and its Stop, no longer known as a round's,
//     was heard as a real turn (a blink, a nudge, a turn ended for the cap).
// So the small state is kept in keep-warm.json beside state.json: the rounds of the last days with what each wrote, each
// session's last measured write and its miss, and the resumed round under way, if any. At the next start the rounds and
// measurements come back, and a session that was mid-round is stopped (ClaudeSessions), its hooks known as the round's
// until then (KeepWarmDesk.MarkTurn).
//
// Pure apart from the file itself: Read and Write take a path; a file that is missing or cannot be read is an empty state,
// never an error the app must handle, since keep-warm only loses a little budget accuracy without it.
public sealed record KeepWarmSaved(
    IReadOnlyList<KeepWarmRound> Rounds,
    IReadOnlyDictionary<string, long> Measured,
    IReadOnlyDictionary<string, DateTimeOffset> Missed,
    KeepWarmSaved.Round? InFlight)
{
    /// <summary>The resumed round that was under way: its session, the copy's id once known, and where it ran.</summary>
    public sealed record Round(Guid TaskId, string SessionId, string? Copy, string Folder, DateTimeOffset IssuedAt);

    public static readonly KeepWarmSaved Empty = new([], new Dictionary<string, long>(), new Dictionary<string, DateTimeOffset>(), null);

    /// <summary>The file's name in Deskbar's state folder.</summary>
    public const string FileName = "keep-warm.json";

    /// <summary>How long a round is remembered: past the longest an ask is kept (its lapse moved over a weekend).</summary>
    public static readonly TimeSpan KeptFor = KeepWarm.AskLapse + TimeSpan.FromDays(3);

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The state as JSON, rounds older than KeptFor before <paramref name="now"/> left out.</summary>
    public string ToJson(DateTimeOffset now) =>
        JsonSerializer.Serialize(this with { Rounds = Rounds.Where(r => now - r.At <= KeptFor).ToList() }, Json);

    /// <summary>The state a file holds, or Empty for a file missing, unreadable or not this shape.</summary>
    public static KeepWarmSaved Read(string path) =>
        Result.Try(() => File.Exists(path) ? JsonSerializer.Deserialize<KeepWarmSaved>(File.ReadAllText(path), Json) : null)
            .Map(saved => saved is null ? Empty : saved with
            {
                Rounds = saved.Rounds ?? [],
                Measured = saved.Measured ?? new Dictionary<string, long>(),
                Missed = saved.Missed ?? new Dictionary<string, DateTimeOffset>(),
            })
            .GetValueOrDefault(Empty);

    /// <summary>Writes the state (through a temporary file, so a crash mid-write leaves the old one whole).</summary>
    public Result Write(string path, DateTimeOffset now) =>
        Result.Try(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, ToJson(now));
            File.Move(temporary, path, overwrite: true);
        }, e => $"keep-warm state not saved: {e.Message}");
}
