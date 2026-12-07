using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// What the misfiled-task sweep knows of each workspace (Deskbar task bfa53bb3, MisfiledTasks in Core): its group, and what
// its Folder says, both as a path and as the GitHub repository checked out there (GitOrigin).
//
// THE REPOSITORY IS READ AT MOST EVERY FIVE MINUTES PER FOLDER (review finding 5). The sweep runs on the UI thread every 30
// seconds, and a Folder on a network drive that is offline can hold a file check for seconds. An answer is kept for
// OriginKept, a found repository and a "none" alike: a none is not kept for good (traps: never cache a lookup failure that
// can succeed later), only until the next read, so a folder cloned a moment ago counts within minutes. A Folder changed to
// another path is a new key and read at once.
public partial class App
{
    static readonly TimeSpan OriginKept = TimeSpan.FromMinutes(5);

    readonly Dictionary<string, (DateTimeOffset Read, Maybe<string> Repo)> origins = new(StringComparer.OrdinalIgnoreCase);

    IReadOnlyList<WorkspaceHome> MoveOfferHomes(IEnumerable<Workspace> workspaces) =>
        workspaces
            .Select(w => (Workspace: w, Folder: string.IsNullOrWhiteSpace(w.Folder) ? Maybe<string>.None : w.Folder.Trim()))
            .Select(w => new WorkspaceHome(w.Workspace.Id, w.Workspace.Name,
                w.Workspace.GroupId is { } group ? group : Maybe<Guid>.None,
                w.Folder.Bind(OriginOf),
                w.Folder.Map(MisfiledTasks.FolderKey)))
            .ToArray();

    Maybe<string> OriginOf(string folder)
    {
        var now = DateTimeOffset.UtcNow;
        if (origins.TryGetValue(folder, out var kept) && now - kept.Read < OriginKept) return kept.Repo;
        var repo = GitOrigin.OfFolder(folder);
        origins[folder] = (now, repo);
        return repo;
    }
}
