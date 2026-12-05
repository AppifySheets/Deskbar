namespace Deskbar.Core.Tasks;

// THE WAKE'S ECHO, for every session (task 0a2ec478, "deskbar word in the terminal, why?"). A message that reaches an idle
// session through its comment waiter (CommentInbox, claude-wait-hook.cmd) wakes it as an asyncRewake hook, and Claude Code
// shows the user only that hook's fixed label (ClaudeHooks.WakeSummary), never the message: the message goes to the model
// alone. The label cannot carry it: it is read from the hook's settings entry when the hook starts at Stop, before any
// message exists, and Claude Code 2.1.336 drops a label a hook sends on its own output outright (measured 2026-12-04 in
// the binary; 2.1.332 still honoured one for Anthropic's own plugins, task fa99f981). So, as the manager already does for
// a page message (ManagerSession.EchoRequest), the session writes it: every message delivered into the inbox carries
// Request once, asking for one line behind Marker before anything else, the user's comment copied or Deskbar's nudge in a
// few words. The task's page already shows the comment, so it hides that line there (ManagerSession.WithoutEcho knows
// both markers, and ClaudeChatStream.Visible applies it to every session's replies).
//
// A Stop nudge ends "Otherwise stop without saying anything" (SessionBriefing.ParkedNudge); the request asks for the line
// even then, since that nudge is exactly the wake the user asked about, and one line costs next to nothing. The Stop
// hook's loop guard (SessionBriefing.OnlyStopNudge) looks for fixed openings, none of which the request contains, so a
// nudge with the request after it still counts as a nudge alone and its turn is not nudged again.
//
// Not every message gets it:
//   * a keep-warm round (SessionBriefing.OnlyKeepWarm) must be answered with OK alone, so it never carries the request;
//   * a manager page message already carries the manager's own (ManagerSession.ByWaiter), so one request is enough;
//   * a message joined to one waiting in the inbox adds none when the inbox already holds one.
// A message that leaves the inbox as a resume's prompt instead (CommentInbox.Take) loses it again (Without): the terminal
// shows a prompt as the user's own line, so there is nothing to echo.
public static class WakeEcho
{
    /// <summary>The start of the line a woken session writes first, saying what woke it.</summary>
    public const string Marker = "> Deskbar:";

    /// <summary>
    /// The waiter's label: the hook entry's rewakeSummary (ClaudeHooks.WakeSummary), which Claude Code shows in the
    /// terminal and also writes into the transcript as the wake's &lt;summary&gt; (ClaudeChat's IsRound reads it there).
    /// </summary>
    public const string Label = "Deskbar woke this session";

    /// <summary>The label before task 0a2ec478: waiters started under the old settings entry and older transcripts carry it.</summary>
    public const string OldLabel = "Deskbar";

    /// <summary>Whether a transcript line is a waiter's wake: its task-notification summary is either label.</summary>
    public static bool IsWakeSummary(string text) =>
        text.Contains($"<summary>{Label}</summary>", StringComparison.Ordinal)
        || text.Contains($"<summary>{OldLabel}</summary>", StringComparison.Ordinal);

    /// <summary>What a message delivered by the waiter carries after it, asking the session to say what woke it.</summary>
    public static readonly string Request =
        $"Deskbar's hook woke you with this, so your terminal shows the user only \"{Label}\", not what "
        + "woke it. So write it before anything else, before your next tool call too: one line, "
        + $"\"{Marker} \" followed by what woke you: the user's comment copied unchanged on that one line (their lines "
        + "joined with \" / \", cut with … after 200 characters), or for Deskbar's own message a few words saying what it "
        + "reported. Write that line even when the message says to stop without saying anything: it is all the user sees. "
        + "Then do what the message needs; if your answer comes right after that line in the same text, leave a blank line "
        + "between. Deskbar hides that line on your task's page.";

    /// <summary>
    /// Whether a message delivered into an inbox that holds <paramref name="waiting"/> (empty when none) should carry the
    /// request: not a keep-warm round, and neither the message nor what waits already carries a request.
    /// </summary>
    public static bool Wants(string message, string waiting) =>
        !SessionBriefing.OnlyKeepWarm(message)
        && !new[] { message, waiting }.Any(text => text.Contains(Request, StringComparison.Ordinal)
                                                   || text.Contains(ManagerSession.EchoRequest, StringComparison.Ordinal));

    /// <summary>The message as the inbox stores it: with the request after it when <see cref="Wants"/> says so.</summary>
    public static string For(string message, string waiting) =>
        Wants(message, waiting) ? message.Trim() + "\n\n" + Request : message;

    /// <summary>The text without the request (and the blank line before it), for a message that becomes a prompt.</summary>
    public static string Without(string text) =>
        text.Replace("\n\n" + Request, "", StringComparison.Ordinal).Replace(Request, "", StringComparison.Ordinal);
}
