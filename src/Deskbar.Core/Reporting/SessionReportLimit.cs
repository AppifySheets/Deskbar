using System.Collections.Immutable;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Reporting;

// HOW OFTEN A SESSION MAY REPORT ON ITS OWN (review of Deskbar task 97354d8c). The briefing says "report it unasked,
// once", but a sentence is not a guard: every report becomes an issue in Deskbar-reports through the relay, and a
// session that misread the rule could file the same thing at the end of every turn, with nobody watching to stop it.
// So the pipe refuses, before anything is sent:
//
//  * the same problem twice from one session: the same first line, compared trimmed and case-blind. A session that
//    finds something new words it differently, and the refusal tells it the first one already went.
//  * more than PerDay reports from one session in a day. A session that has found five Deskbar bugs in a day is better
//    read by a person than trusted with a sixth.
//
// Kept in memory only: a restart forgets it, which at worst allows one more of each, and nothing has to be stored for it.
// One instance lives in the app's RemoteControl, which serves every request on the UI thread, so it needs no lock.
public sealed class SessionReportLimit
{
    public const int PerDay = 5;

    static readonly TimeSpan Day = TimeSpan.FromDays(1);

    // Per session: when each report was let through, and the first lines already sent.
    ImmutableDictionary<string, (ImmutableList<DateTimeOffset> Sent, ImmutableHashSet<string> Lines)> sessions =
        ImmutableDictionary<string, (ImmutableList<DateTimeOffset>, ImmutableHashSet<string>)>.Empty;

    /// <summary>
    /// Lets a session's report through and remembers it, or says why not. Call it only once the report is otherwise
    /// ready to go, so a report refused for another reason (empty, too long) does not count.
    /// </summary>
    public Result Admit(string session, string text, DateTimeOffset now)
    {
        var line = FirstLine(text);
        var (sent, lines) = sessions.TryGetValue(session, out var known)
            ? (known.Sent.RemoveAll(at => now - at >= Day), known.Lines)
            : (ImmutableList<DateTimeOffset>.Empty, ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase));

        if (lines.Contains(line))
            return Result.Failure("You already reported this problem in this session (same first line); it is not sent again.");
        if (sent.Count >= PerDay)
            return Result.Failure($"This session has sent {PerDay} reports in the last day, the most it may send on its own; tell the user about this one instead.");

        sessions = sessions.SetItem(session, (sent.Add(now), lines.Add(line)));
        return Result.Success();
    }

    static string FirstLine(string text) =>
        text.ReplaceLineEndings("\n").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
}
