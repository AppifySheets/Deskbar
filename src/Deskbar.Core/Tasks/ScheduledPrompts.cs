using System.Text.RegularExpressions;

namespace Deskbar.Core.Tasks;

// A SCHEDULED PROMPT IS NOT THE USER (Deskbar-reports #39, #44, #45). A session's own CronCreate, ScheduleWakeup or /loop
// wake-up submits its prompt as a UserPromptSubmit, and Claude Code's hook input carries nothing that tells it from a
// prompt the user typed (the hooks reference lists no origin field; the transcript's turnOrigin "scheduled" is not in the
// hook's JSON). Counted as the user's reply, it set a waiting question aside on every firing, so a session that checked
// the running version on a cron (the very check RepoWatch.DeployMergedText asks for) had to run `task ask --again` after
// each one.
//
// What the hooks DO carry is the Stop hook's session_crons: every scheduled wake-up of the session with the prompt it will
// submit (ClaudeHookEvent.ScheduledPrompts). A cron fires only while the session is idle, so a Stop always came first and
// named it. RemoteControl keeps the last Stop's list per session, and a prompt that matches one of them is not the user's
// (RemoteControl.TheUserTyped).
//
// THE MATCH IS EXACT, measured on 2026-12-12 in this machine's transcripts: all 162 scheduled turns found (149 cron, 13
// /loop) carried their CronCreate or ScheduleWakeup prompt unchanged as the prompt. The one exception is documented: the
// hook's copy of a prompt over 1000 characters is cut there and ends "… [+N chars]", so such an entry matches a prompt
// that starts with its first 1000 characters. A user who types a cron's exact words is taken for the cron; that costs
// nothing worse than the session running `task answered` itself, which Ruling 49 already asks of it.
public static class ScheduledPrompts
{
    // The marker Claude Code puts after a prompt it cut at 1000 characters: "… [+N chars]".
    static readonly Regex CutMarker = new(@"… \[\+\d+ chars\]$", RegexOptions.CultureInvariant);

    /// <summary>Whether <paramref name="prompt"/> is what one of <paramref name="scheduled"/> submits when it fires.</summary>
    public static bool Fired(IReadOnlyList<string> scheduled, string prompt) =>
        scheduled.Any(entry => Matches(entry, prompt));

    static bool Matches(string entry, string prompt) =>
        CutMarker.Match(entry) is { Success: true } cut
            ? entry[..cut.Index] is { Length: > 0 } head && prompt.StartsWith(head, StringComparison.Ordinal)
            : entry.Trim() is { Length: > 0 } whole && whole == prompt.Trim();
}
