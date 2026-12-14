using System.Collections.Immutable;
using System.IO;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE PLACEMENT CHECK'S CALL (Core's PlacementCheck has the why, the prompt and the parser; HostedStarts asks it before an
// auto start that would leave this PC, Deskbar task baf4e710). Run here because this class owns the claude CLI and the
// list of Deskbar's own one-shot session ids (probeIds), which keeps the call out of the session list and the usage
// meter's "started by the user" count, as the triage's call is kept.
public sealed partial class ClaudeSessions
{
    /// <summary>
    /// Whether the task needs this PC, asked of Haiku in one `claude -p` call; none when the call decided nothing (no
    /// claude, a timeout, an answer that did not parse), which the caller reads as "place it as before". Called on the UI
    /// thread; the call runs off it and the answer comes back on it.
    /// </summary>
    public Task<Maybe<PlacementNeed>> CheckPlace(TaskItem task, IReadOnlyList<Core.Remote.ServerLink> servers)
    {
        var now = scheduler.Now;
        var sessionId = Guid.NewGuid().ToString();
        probeIds = probeIds.Where(pair => now - pair.Value < ProbeKept).ToImmutableDictionary().SetItem(sessionId, now);
        var workspace = task.WorkspaceId.Bind(id => manager.State.Workspaces.TryFirst(w => w.Id == id)).Map(w => w.Name).GetValueOrDefault("");
        var arguments = PlacementCheck.Arguments(PlacementCheck.Prompt(task, workspace, Environment.MachineName, servers,
            manager.State.PlacementHints ?? "", manager.State.RemoteLabels), sessionId);
        var id = task.Id.ToString()[..8];
        trace?.Invoke($"claude sessions: placement check of {id}");
        return OffThread(() => cli.Run(arguments, Path.GetTempPath(), PlacementCheck.Timeout))
            .Select(output => output.Bind(text => PlacementCheck.Parse(text, servers)).Match(
                need => Maybe.From(need),
                error =>
                {
                    trace?.Invoke($"claude sessions: placement check of {id} decided nothing: {Clip(error)}".ReplaceLineEndings(" "));
                    return Maybe<PlacementNeed>.None;
                }))
            .Catch<Maybe<PlacementNeed>, Exception>(e =>
            {
                trace?.Invoke($"claude sessions: placement check of {id} failed: {e.Message}");
                return Observable.Return(Maybe<PlacementNeed>.None);
            })
            .DefaultIfEmpty(Maybe<PlacementNeed>.None)
            .FirstAsync()
            .ToTask();
    }
}
