using System.IO;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// WHAT `task health` ANSWERS FROM (Deskbar-reports #37). The rules are Core's SessionHealth; this gathers what they read:
// Claude Code's list, the claude processes, the claims of starts not listed yet, the transcripts, Claude Code's job
// records and the paired servers' rows. It only reads.
//
// The list is read afresh, since the question is usually about the last few seconds. On a machine slow enough for the
// question to come up, that read may fail or run out its time (ReadTimeout), so the last list Deskbar's poll read stands
// in then, and the answer says so.
public sealed partial class ClaudeSessions
{
    /// <summary>
    /// Every claude process that names a session. Nothing by default, so a test looks at no real process; the app hands in
    /// SessionProcesses.Running.
    /// </summary>
    public Func<IReadOnlyList<SessionProcess>> RunningProcesses { get; init; } = () => [];

    /// <summary>What the paired servers say of a hosted session (HostedStarts.HealthOf). Set once the link is built.</summary>
    public Func<TaskSession, Maybe<HostedHealth>> HostedHealthOf { get; set; } = _ => Maybe<HostedHealth>.None;

    /// <summary>The starts of a task the servers refused (HostedStarts.RefusedOf). Set once the link is built.</summary>
    public Func<Guid, IReadOnlyList<RefusedStartOn>> RefusedStartsOf { get; set; } = _ => [];

    // The last good read of the list and when it was asked for, or none before the first; `Heard` hands each to liveRead,
    // which replays its last value to a new subscriber at once.
    Maybe<AgentsRead> LastRead()
    {
        var last = Maybe<AgentsRead>.None;
        using (liveRead.Subscribe(read => last = read)) return last;
    }

    /// <summary>The facts as Deskbar's last poll left them, with no look at the processes. Called on the UI thread.</summary>
    public HealthFacts PolledHealth() => Facts(Polled("Claude Code's list of sessions has not been read yet.", "it was not read again for this answer"), Maybe<IReadOnlyList<SessionProcess>>.None);

    /// <summary>
    /// The facts with the list and the processes read now. Called on the UI thread; the returned task completes there and
    /// never faults: a read that fails leaves the last poll's list, or the reason when there is none.
    /// </summary>
    public Task<HealthFacts> FreshHealth()
    {
        var askedAt = scheduler.Now;
        return OffThread(async () =>
            {
                // Both at once: the reply has a limited time (App.LaterBudget), and neither read needs the other.
                var processes = Task.Run(() => Result.Try(() => RunningProcesses()));
                var listed = (await cli.Run(AgentsArguments, null, ReadTimeout).ConfigureAwait(false)).Bind(ClaudeAgents.Parse);
                return (Listed: listed, Processes: await processes.ConfigureAwait(false));
            })
            .Catch((Exception e) => Observable.Return((Listed: Result.Failure<IReadOnlyList<ClaudeAgent>>(e.Message), Processes: Result.Failure<IReadOnlyList<SessionProcess>>(e.Message))))
            .Select(read => Facts(
                read.Listed.Match(
                    list => (Result.Success<IReadOnlyCollection<ClaudeAgent>>(list), askedAt, Maybe<string>.None),
                    why => Polled(why, why)),
                read.Processes.Match(found => Maybe.From(found), _ => Maybe<IReadOnlyList<SessionProcess>>.None)))
            .TakeUntil(stopping)
            .DefaultIfEmpty(PolledHealth())
            .ToTask();
    }

    // The last poll's list, marked as the older one it is with `note`; with no list yet, a failure saying `none`.
    (Result<IReadOnlyCollection<ClaudeAgent>> Listed, DateTimeOffset At, Maybe<string> Stale) Polled(string none, string note) =>
        LastRead().Match(
            read => (Result.Success(read.Agents), read.ReadAt, Maybe.From($"This is the list as Deskbar last read it: {note}")),
            () => (Result.Failure<IReadOnlyCollection<ClaudeAgent>>(none), scheduler.Now, Maybe<string>.None));

    HealthFacts Facts((Result<IReadOnlyCollection<ClaudeAgent>> Listed, DateTimeOffset At, Maybe<string> Stale) list, Maybe<IReadOnlyList<SessionProcess>> processes) =>
        new(list.Listed, list.At, processes)
        {
            Stale = list.Stale,
            TranscriptExists = TranscriptExists,
            FolderExists = session => string.IsNullOrEmpty(session.Folder) || folderExists(session.Folder),
            LastActivity = LastActivityOf,
            JobRecord = shortId => HostedOutcome.Of(Path.Combine(claudeHome, "jobs"), shortId),
            Hosted = session => HostedHealthOf(session),
            Unlisted = taskId => claims.Where(claim => claim.Value.TaskId == taskId)
                .Select(claim => new UnlistedStart(claim.Key, claim.Value.Folder, claim.Value.At, !claim.Value.Copy && LateListing.Holds(claim.Value.At, scheduler.Now)))
                .ToArray(),
            Refused = taskId => RefusedStartsOf(taskId),
        };

    // The newest write of the session's transcript and its helpers' (as LastSignOf, for one session, ended or not). A
    // hosted session's is its mirrored copy's, which is written as the lines arrive from the server.
    Maybe<DateTimeOffset> LastActivityOf(TaskSession session)
    {
        try
        {
            return TranscriptToRead(session).Where(File.Exists).Bind(path => SubagentFiles.WritesOf(path)
                .Append(new DateTimeOffset(File.GetLastWriteTimeUtc(path)))
                .OrderByDescending(at => at).TryFirst());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Maybe<DateTimeOffset>.None;
        }
    }
}
