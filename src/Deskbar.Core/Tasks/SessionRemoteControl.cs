using System.Text.Json;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// REMOTE CONTROL ON FOR ONE TASK SESSION, FROM ITS TASK'S WINDOW (Deskbar task c1c2d155, Petre: "add the enable
// remote-control on a session, so i can transfer to mobile, in the task window"). Task sessions start with Remote Control
// held off (ClaudeStart.RemoteControlOff, task 1c9eefdf: a dozen of them would bury the manager in the Claude app's list),
// so this turns it on for the one session he wants to carry on from his phone, and hands him its claude.ai link.
//
// How, measured 2026-12-16 on IT-PC094 with Claude Code 2.1.348 on throwaway background sessions started with
// `--settings {"remoteControlAtStartup":false}`:
//  * Typing `/remote-control` and Enter into a hidden `claude attach` (ClaudeAttach, the pipes the mode switch uses) turns
//    it on in the running session: same session id, its saved options (model, settings layer, name) kept, its background
//    jobs untouched. The screen then prints "/remote-control is active · Continue here, on your phone, or at
//    https://claude.ai/code/session_<id>", and the job's state.json gains "bridgeSessionId": "cse_<same id>".
//  * The FIRST time on a machine Claude Code asks first: a dialog "Remote Control ... 1. Enable Remote Control  2. Never
//    mind", cursor on 1. Enter picks it. After that one confirm it never asked again on that machine, so the dialog may
//    or may not come, and Enter is pressed only when it is on the screen (an Enter with nothing to answer would send an
//    empty prompt).
//  * In the middle of a turn it works the same: the command ran at once, and the turn went on to its end.
//  * Ruled out: a resume carrying "/remote-control" as its message (`claude --bg --resume <id> "/remote-control"`) shows
//    the same dialog with nobody to answer it, and a resume with the --remote-control flag starts a COPY under a new id
//    that drops the session's model, name and settings (ClaudeStart's notes on resumes).
//  * On a session that has it on already, /remote-control opens a different dialog, to disconnect. So the job's
//    state.json is read first (BridgeLink), and a session with a bridge gets its link back without a key typed; should a
//    dialog without the Enable option come up anyway, Esc closes it untouched.
public static class SessionRemoteControl
{
    /// <summary>What is typed into the session.</summary>
    public const string Command = "/remote-control";

    /// <summary>The Enter key as a terminal sends it.</summary>
    public const string Enter = "\r";

    /// <summary>The Esc key, to close a dialog this did not mean to open.</summary>
    public const string Escape = "\u001b";

    /// <summary>The dialog's option that turns it on (see the header): Enter is pressed only while it is on the screen.</summary>
    public const string EnableOption = "Enable Remote Control";

    /// <summary>
    /// How long after the attach before the first key: the attach replays the chat first, and a key sent before the
    /// session takes input is lost (ModeSwitch measured the same; ScreenPresser waits as long).
    /// </summary>
    public static readonly TimeSpan AttachSettle = TimeSpan.FromSeconds(4);

    /// <summary>Between the command's text and its Enter, so the command menu has drawn the match Enter picks.</summary>
    public static readonly TimeSpan TypeSettle = TimeSpan.FromMilliseconds(700);

    /// <summary>How often the screen is read while waiting for the dialog or the link.</summary>
    public static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// How long the link may take after Enter. It came within a few seconds in every probe (the bridge registers with
    /// claude.ai); this leaves room for a slow network before the attempt counts as failed.
    /// </summary>
    public static readonly TimeSpan Within = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a caller waits for the whole of it: the settle, the typing, the wait for the link, and a server's link and
    /// `claude agents` read on top for a hosted session (HostedActSender).
    /// </summary>
    public static readonly TimeSpan Longest = TimeSpan.FromSeconds(75);

    // A session's page on claude.ai, as the screen prints it. The id is letters and digits (measured: session_01AcAc...).
    static readonly Regex Link = new(@"https://claude\.ai/code/session_[A-Za-z0-9]+", RegexOptions.Compiled);

    /// <summary>The last claude.ai session link in <paramref name="screen"/>, escape codes ignored, or none.</summary>
    public static Maybe<string> LinkIn(string screen) =>
        // Looked for in the text with the escape codes taken out AND as it came: a cursor move inside the line would split
        // the link in the raw text, while a hyperlink escape (OSC 8) carries it whole in the raw text.
        new[] { ResumeLanding.StripEscapes(screen), screen }
            .Select(text => Link.Matches(text))
            .Where(found => found.Count > 0)
            .Select(found => found[^1].Value)
            .TryFirst();

    /// <summary>
    /// The claude.ai link of a session's Remote Control bridge, from its background job's state.json text (the
    /// "bridgeSessionId": "cse_X" field the header names; the page is session_X), or none: no bridge, or not readable.
    /// </summary>
    public static Maybe<string> BridgeLink(string stateJson)
    {
        try
        {
            using var document = JsonDocument.Parse(stateJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("bridgeSessionId", out var bridge)
                && bridge.ValueKind == JsonValueKind.String
                && bridge.GetString() is { } id
                && id.StartsWith("cse_", StringComparison.Ordinal)
                && id.Length > 4
                && id[4..].All(char.IsAsciiLetterOrDigit)
                    ? Maybe.From($"https://claude.ai/code/session_{id[4..]}")
                    : Maybe<string>.None;
        }
        catch (JsonException)
        {
            return Maybe<string>.None;
        }
    }

    /// <summary>
    /// <see cref="BridgeLink(string)"/> of the background job <paramref name="shortId"/> under <paramref name="jobsRoot"/>
    /// (Claude Code's config folder's jobs). None when the short id is not a plain name (it came from a process's output and
    /// becomes part of a path), or the file is missing or cannot be read right now (Claude Code rewrites it as it runs).
    /// </summary>
    public static Maybe<string> BridgeLinkOf(string jobsRoot, string shortId)
    {
        if (shortId.Length == 0 || !shortId.All(char.IsAsciiLetterOrDigit)) return Maybe<string>.None;
        try
        {
            var path = Path.Combine(jobsRoot, shortId, "state.json");
            return File.Exists(path) ? BridgeLink(File.ReadAllText(path)) : Maybe<string>.None;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Maybe<string>.None;
        }
    }

    /// <summary>
    /// Turns Remote Control on in the session <paramref name="terminal"/> is attached to (the steps of the header): the
    /// command typed, the Enable option pressed if the dialog comes, then the link the screen prints. Fails, with the reason,
    /// when no link came within <see cref="Within"/>. Run it off the UI thread; the caller disposes the terminal.
    /// </summary>
    public static async Task<Result<string>> TurnOn(IAttachedTerminal terminal, Func<TimeSpan, Task> delay)
    {
        await delay(AttachSettle);
        // Only what the session draws from here on counts: the replay before it can hold an older link (Remote Control
        // that was on once and was disconnected) or the words of an older dialog.
        var mark = terminal.Output.Length;
        string Fresh() => terminal.Output is var all && all.Length > mark ? all[mark..] : "";
        terminal.Send(Command);
        await delay(TypeSettle);
        terminal.Send(Enter);
        var pressed = false;
        var waited = TimeSpan.Zero;
        while (waited < Within)
        {
            await delay(Poll);
            waited += Poll;
            var fresh = Fresh();
            if (LinkIn(fresh).TryGetValue(out var link)) return link;
            if (!pressed && ResumeLanding.StripEscapes(fresh).Contains(EnableOption, StringComparison.Ordinal))
            {
                terminal.Send(Enter);
                pressed = true;
            }
        }
        // Nothing came: close whatever the command may have opened (a disconnect dialog, the command menu), so the session
        // is not left waiting on a question nobody sees.
        terminal.Send(Escape);
        return Result.Failure<string>(pressed
            ? "Claude Code was asked to turn it on, but printed no link"
            : "the session showed neither Remote Control's question nor its link");
    }
}
