using System.Text.Json;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests;

// The hook JSON and parsed requests the hosted-question tests share (plan docs/superpowers/plans/2026-12-11-hosted-permission-
// cards.md). A question that crosses the link is its hook JSON, so every request here is read from JSON as the script sends it.
internal static class HostedQuestionFixtures
{
    // The tool_input of a dialog the card can draw: one question with two options.
    public const string ColourInput =
        """{"questions":[{"question":"Pick a colour","header":"Colour","options":[{"label":"Red","description":"warm"},{"label":"Blue","description":"cool"}],"multiSelect":false}]}""";

    public static string BashHook(string session = "s1", string command = "git push") =>
        $$$"""{"session_id":"{{{session}}}","transcript_path":"t","cwd":"C:\\repos\\proj1","permission_mode":"default","hook_event_name":"PermissionRequest","tool_name":"Bash","tool_input":{"command":{{{JsonSerializer.Serialize(command)}}},"description":"d"}}""";

    public static string DialogHook(string session = "s1") =>
        $$$"""{"session_id":"{{{session}}}","transcript_path":"t","cwd":"C:\\repos\\proj1","permission_mode":"default","hook_event_name":"PermissionRequest","tool_name":"AskUserQuestion","tool_input":{{{ColourInput}}}}""";

    public static PermissionRequest Bash(string session = "s1", string command = "git push") => PermissionRequest.Parse(BashHook(session, command)).Value;

    public static PermissionRequest Dialog(string session = "s1") => PermissionRequest.Parse(DialogHook(session)).Value;
}
