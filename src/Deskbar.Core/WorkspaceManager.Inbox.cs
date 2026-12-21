using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core;

// The Claude inbox's two pieces of state.json (part 2 of the PR comment watch, docs/superpowers/specs/2026-12-09-pr-comment-watch-design.md):
// the team intake setting (AppState.TeamIntakeRepos), which Manage's box and `intake list|add|remove` change, and the
// threads the inbox leaves for good after losing a claim (AppState.InboxLeftAlone), which ClaudeInbox adds to. Both go
// through Persist like every other setting, so a change is saved at once and StateChanged tells Manage to redraw its box.
public sealed partial class WorkspaceManager
{
    /// <summary>
    /// Replaces the team intake with <paramref name="repos"/>, normalised (TeamIntake.Normalised); a list holding a line that
    /// is not "owner/repo" is refused whole and changes nothing. An unchanged list writes nothing.
    /// </summary>
    public Result SetTeamIntakeRepos(IEnumerable<string> repos) =>
        TeamIntake.Normalised(repos)
            .Tap(list => { if (!TeamIntake.SameAs(list, State.TeamIntakeRepos)) Persist(State with { TeamIntakeRepos = list }); });

    /// <summary>Adds one "owner/repo" to the team intake at its end; one already there, in any case, changes nothing.</summary>
    public Result AddTeamIntakeRepo(string repo) =>
        TeamIntake.Repo(repo).Bind(r => SetTeamIntakeRepos(State.TeamIntakeRepos.Append(r)));

    /// <summary>Takes one "owner/repo" (any case) out of the team intake, or says it was not in it.</summary>
    public Result RemoveTeamIntakeRepo(string repo) =>
        TeamIntake.Repo(repo)
            .Ensure(r => State.TeamIntakeRepos.Contains(r, StringComparer.OrdinalIgnoreCase), r => $"{r} is not in the team intake.")
            .Bind(r => SetTeamIntakeRepos(State.TeamIntakeRepos.Where(kept => !string.Equals(kept, r, StringComparison.OrdinalIgnoreCase))));

    /// <summary>
    /// The user's Claude Duet chat (AppState.DuetChatId, DuetChat): its id or claude.ai link, kept as the id; blank or "off"
    /// removes it. Anything else is refused and changes nothing.
    /// </summary>
    public Result SetDuetChat(string address) =>
        (IsOff(address) ? Result.Success<string?>(null) : DuetChat.Id(address).Map(id => (string?)id))
            .Tap(id => { if (State.DuetChatId != id) Persist(State with { DuetChatId = id }); });

    static bool IsOff(string address) =>
        string.IsNullOrWhiteSpace(address) || address.Trim().Equals("off", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Remembers that the Claude inbox leaves the thread <paramref name="key"/> (IssueLink.Key) for good, across restarts.
    /// A key already kept writes nothing.
    /// </summary>
    public void LeaveInboxThreadAlone(string key)
    {
        if (!State.InboxLeftAlone.Contains(key, StringComparer.Ordinal))
            Persist(State with { InboxLeftAlone = [.. State.InboxLeftAlone, key] });
    }
}
