using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHERE A SESSION'S HELPER AGENTS WRITE (Deskbar task fa05e53b, reports #180 and #182). A session's main transcript is
// <projects>/<project>/<session>.jsonl, and its helpers' calls go to files of their own beside it, at two depths:
//
//   <project>/<session>/subagents/agent-*.jsonl                      a subagent (the Agent tool)
//   <project>/<session>/subagents/workflows/<run id>/agent-*.jsonl   an agent of a Workflow run
//
//   <project>/<session>/subagents/model-calls/calls.jsonl.record     the calls Claude Code makes for itself: a compaction's
//                                                                    (ClaudeUsage's header, Deskbar task ee8fa37d)
//
// All are the session's spend. The usage reader and the digest each listed the first depth only, so a Workflow's agents
// counted nowhere: on report #180 a run of 19 agents moved the meter 24 points and this machine's transcripts explained 0.3
// of them. So the layout is written down once, here, for the usage reader, the digest and the
// audit, and the hosted sessions' mirror. The listing goes
// down every level under `subagents`, not just the two known ones: a file that holds no billed call adds nothing, and one
// call written in two files counts once by its key (UsageCall.Key).
public static class SubagentFiles
{
    /// <summary>The folder beside a session's transcript that its helpers' transcripts are under.</summary>
    public const string Folder = "subagents";

    /// <summary>The folder under <see cref="Folder"/> that holds one folder per Workflow run.</summary>
    public const string Workflows = "workflows";

    /// <summary>The folder under <see cref="Folder"/> that holds the record of the calls Claude Code makes for itself.</summary>
    public const string ModelCalls = "model-calls";

    /// <summary>What a file in <see cref="ModelCalls"/> ends with: not a transcript's extension, so a "*.jsonl" listing misses it.</summary>
    public const string RecordExtension = ".jsonl.record";

    /// <summary>The pattern that lists transcripts and records alike; <see cref="Holds"/> then drops what is neither.</summary>
    public const string Pattern = "*" + Extension + "*";

    const string Extension = ".jsonl";

    /// <summary>
    /// How long a main transcript may have been silent and still be looked at for helpers that are writing
    /// (<see cref="WrittenSince"/>). It bounds the listing: without it every old session's folder would be opened on every sum.
    /// </summary>
    public static readonly TimeSpan QuietMain = TimeSpan.FromHours(12);

    // A folder that cannot be opened is skipped rather than ending the listing. No attribute is skipped: a file on a
    // deduplicated volume is a reparse point, and its calls count like any other's.
    static readonly EnumerationOptions EveryLevel =
        new() { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };

    /// <summary>
    /// The transcripts of the helpers of the session whose main transcript this is, at every depth. Empty when it has none;
    /// a folder that vanishes while it is listed lists as empty.
    /// </summary>
    public static IReadOnlyList<string> Of(string transcript)
    {
        var folder = Path.Combine(Path.GetDirectoryName(transcript) ?? "", Path.GetFileNameWithoutExtension(transcript), Folder);
        try
        {
            return Directory.Exists(folder) ? Directory.EnumerateFiles(folder, Pattern, EveryLevel).Where(Holds).ToArray() : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Whether a file can hold calls, by its path: a transcript, or a record of Claude Code's own calls.</summary>
    public static bool Holds(string path) => path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) || IsRecord(path);

    /// <summary>Whether a file is a record of Claude Code's own calls: a <see cref="RecordExtension"/> file in <see cref="ModelCalls"/>.</summary>
    public static bool IsRecord(string path) =>
        path.EndsWith(RecordExtension, StringComparison.OrdinalIgnoreCase)
        && Path.GetFileName(Path.GetDirectoryName(path)) == ModelCalls;

    /// <summary>When each helper's transcript was last written: whether a helper is at work now (Deskbar task b67fb992).</summary>
    // Not the record of Claude Code's own calls: a compaction writes it, and an idle session just compacted has no helper out.
    public static IEnumerable<DateTimeOffset> WritesOf(string transcript) => Of(transcript).Where(file => !IsRecord(file)).Select(WrittenAt);

    /// <summary>
    /// The last write of the helper a background job is: a subagent's own file, or the newest file of a Workflow run's folder.
    /// None when it has written nothing yet, and for a job that writes no transcript (a command, a Monitor).
    /// </summary>
    // Picked out of the listing by name, never by joining the id into a path: both ids come from the transcript's text.
    public static Maybe<DateTimeOffset> LastWriteOf(string transcript, BackgroundJob job) =>
        Of(transcript)
            .Where(file => job.Kind switch
            {
                BackgroundKind.Agent => Path.GetFileName(file) == "agent-" + job.Id + Extension,
                BackgroundKind.Workflow => job.Run.Length > 0 && Path.GetFileName(Path.GetDirectoryName(file)) == job.Run,
                _ => false,
            })
            .Select(WrittenAt)
            .OrderByDescending(at => at)
            .TryFirst();

    static DateTimeOffset WrittenAt(string file) => new(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);

    /// <summary>
    /// Whether the session wrote anything since <paramref name="after"/>, itself or through a helper. A session that waits
    /// on a Workflow writes nothing of its own meanwhile, so when the five-hour window resets during the run its main
    /// transcript is older than the window while its agents spend from it.
    /// </summary>
    public static bool WrittenSince(FileInfo transcript, DateTime after) =>
        transcript.LastWriteTimeUtc >= after
        || (transcript.LastWriteTimeUtc >= after - QuietMain
            && Of(transcript.FullName).Any(file => File.GetLastWriteTimeUtc(file) >= after));

    /// <summary>
    /// A helper's transcript lines, to be read together with its session's: the lines that would start a turn are left out.
    /// A helper's prompt is no turn of the session's, and one taken for a turn would give the calls after it to "typed"
    /// instead of the wake that started the work (ClaudeTurns, WakeLedger.Attribute). A subagent's lines say isSidechain,
    /// which ClaudeTurns skips already; this holds without that mark, as UsageReader.TurnStartsOf does for the alarm by
    /// reading turns from the main transcript alone.
    /// </summary>
    public static IEnumerable<string> WithoutTurns(IEnumerable<string> lines) =>
        lines.Where(line => ClaudeTurns.PromptsOf([line]).Count == 0);

    /// <summary>
    /// Which session a transcript under the projects folder belongs to, by where it lies, and whether a helper wrote it;
    /// none for any other file.
    /// </summary>
    public static Maybe<(string SessionId, string Project, bool Subagent)> OwnerOf(string projectsDir, string path) =>
        Path.GetRelativePath(projectsDir, path).Split(Path.DirectorySeparatorChar) switch
        {
            [var project, var file] => Maybe.From((Path.GetFileNameWithoutExtension(file), project, false)),
            [var project, var session, Folder, _, ..] => Maybe.From((session, project, true)),
            _ => Maybe<(string, string, bool)>.None,
        };
}
