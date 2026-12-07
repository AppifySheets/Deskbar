using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// What the misfiled-task sweep knows of each workspace (Deskbar task bfa53bb3, MisfiledTasks in Core): its group, and what
// its Folder says, both as a path and as the GitHub repository checked out there (GitOrigin). Read afresh on every sweep,
// so a Folder set or a checkout cloned a moment ago counts on the next one.
public partial class App
{
    static IReadOnlyList<WorkspaceHome> MoveOfferHomes(IEnumerable<Workspace> workspaces) =>
        workspaces
            .Select(w => (Workspace: w, Folder: string.IsNullOrWhiteSpace(w.Folder) ? Maybe<string>.None : w.Folder.Trim()))
            .Select(w => new WorkspaceHome(w.Workspace.Id, w.Workspace.Name,
                w.Workspace.GroupId is { } group ? group : Maybe<Guid>.None,
                w.Folder.Bind(GitOrigin.OfFolder),
                w.Folder.Map(MisfiledTasks.FolderKey)))
            .ToArray();
}
