using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Remote;

// THE SET OF QUESTIONS A SERVER RELAYS (plan docs/superpowers/plans/2026-12-11-hosted-permission-cards.md). The server's
// relay (HostedQuestionRelay in the app) sends the client every question it holds for a hosted session, as one
// HostedQuestions message, whenever the set changes, on every connection and every so often while it holds any. This
// builds the set from the desk: pure, so the size rules are tested without a link.
//
// SIZE (the plan's R1). The link ends the connection on a frame over 1 MB (LinkWire), and a set that ended it would be
// sent again on the next connection and end that one too. So a question's hook JSON is cut whenever it passes CutAbove
// (every string over CutStringsTo cut, with HostedCallFallback's marker, which the card then shows where the text stops),
// and the set is filled oldest first up to SetBudget. A question that still does not fit is left out: its session keeps
// Claude Code's own dialog on the server, which it has in any case.
public static class HostedQuestionSet
{
    /// <summary>A question's hook JSON longer than this is cut.</summary>
    public const int CutAbove = 64 * 1024;

    /// <summary>What every long string of a cut question's hook JSON is cut to.</summary>
    public const int CutStringsTo = 16 * 1024;

    /// <summary>The most the set's questions may add up to, well under the link's 1 MB frame.</summary>
    public const int SetBudget = 600 * 1024;

    /// <summary>
    /// The set for <paramref name="relayed"/> (PermissionDesk.Relayed, the oldest first): each question with the client's
    /// task its session works for (<paramref name="taskOf"/>, from the server's hosted records; a session no longer on a
    /// record is left out, its question stays with the server's terminal), its hook JSON cut when big, and the hold it has
    /// left. <paramref name="left"/> names the questions that did not fit, so the caller can trace them.
    /// </summary>
    public static (IReadOnlyList<HostedQuestion> Questions, IReadOnlyList<Guid> Left) Of(IEnumerable<PermissionDesk.Pending> relayed,
        Func<string, Maybe<Guid>> taskOf, DateTimeOffset now)
    {
        var candidates = relayed
            .Where(p => p.RelayId.HasValue && !p.IsCopy && now < p.Until && p.Request.Hook is { Length: > 0 })
            .Select(p => (Pending: p, Task: taskOf(p.Request.SessionId)))
            .Where(c => c.Task.HasValue)
            .Select(c => new HostedQuestion(c.Pending.RelayId!.Value, c.Task.Value, c.Pending.Request.SessionId,
                c.Pending.Request.Hook!, (long)(c.Pending.Until - now).TotalMilliseconds))
            .Select(q => Size(q) <= CutAbove ? q : q with { Hook = HostedCallFallback.CutJson(q.Hook, CutStringsTo) })
            .ToList();
        // Filled in order while the budget lasts; the running total is threaded through Aggregate, so a big question
        // that does not fit does not stop a small one after it.
        var (kept, left, _) = candidates.Aggregate(
            (Kept: ImmutableList<HostedQuestion>.Empty, Left: ImmutableList<Guid>.Empty, Used: 0),
            (acc, q) =>
            {
                var size = Size(q);
                return acc.Used + size > SetBudget ? (acc.Kept, acc.Left.Add(q.Id), acc.Used) : (acc.Kept.Add(q), acc.Left, acc.Used + size);
            });
        return (kept, left);
    }

    // A question's share of the frame, MEASURED as the link writes it (the review of the code): LinkJson escapes every
    // non-ASCII character as \uXXXX and the hook JSON is escaped once more inside the message, so a Georgian text costs up
    // to six times its length. The writer's output is ASCII, so its length is the byte count.
    static int Size(HostedQuestion q) => LinkJson.Write(new HostedQuestions(0, [q])).Length;
}
