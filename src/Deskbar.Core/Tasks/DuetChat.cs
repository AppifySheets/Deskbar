using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE ADDRESS OF THE USER'S CLAUDE DUET CHAT (Deskbar-reports #174 and #175; AppState.DuetChatId). The project assistants
// send that chat what needs the user (ManagerSession.Briefing, AssistantWakes), and this is the only way they find it.
//
// AN ID, NEVER A NAME. The Duet chat is a cloud session and Claude Code's ListAgents does not list it, also with Remote
// Control on (measured on 2026-12-20: 33 local and 9 Remote Control sessions listed, no cloud one). Told to look for it
// there, the iam.ge assistant and the manager both took a task session with "Claude Duet" in its title for it and sent it
// the user's alerts. SendMessage to the cloud session's own id does arrive: the user confirmed it on their phone the same
// day. It needs Remote Control on in the sender, which the assistants start with and task sessions do not.
//
// SET BY THE USER: Settings' "Claude Duet chat" box and `duet-chat <id or link>|off`. Not set: nothing is sent to Duet.
public static partial class DuetChat
{
    // The whole text is the id, or a claude.ai link with the id as a part of its path. Nothing looser: the id is written
    // into the assistant's prompt, so no other text may ride along with it.
    [GeneratedRegex(@"^(?:https://claude\.ai/(?:[\w-]+/)*)?(?<id>session_[A-Za-z0-9]+)/?(?:[?#]\S*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex Address();

    /// <summary>The cloud session id in <paramref name="text"/>, an id or the chat's claude.ai link; or why there is none.</summary>
    public static Result<string> Id(string text) =>
        Address().Match(text.Trim()) is { Success: true } match
            ? match.Groups["id"].Value
            : Result.Failure<string>($"\"{text.Trim()}\" is not a Claude Duet chat address. Give the chat's id (session_...) or its claude.ai link.");
}
