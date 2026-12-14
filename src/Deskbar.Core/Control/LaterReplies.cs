using System.Collections.Immutable;
using System.Globalization;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Control;

// ANSWERS THAT COME A FEW SECONDS LATE, WITHOUT HOLDING THE PIPE (Deskbar-reports #88, review of the fix).
//
// `task restart --on` waits for its move's checks so a refusal can be its answer (ControlReply.Later). The control pipe has
// ONE instance (ControlPipeServer) and serves one client at a time, so a reply held open for those seconds would make every
// other session's hook miss its half-second connect, silently. The pipe already has a way around that, made for a hosted
// session's calls (HostedCalls, ControlClient.Answered): it answers Pending at once, "<ticket> <budget ms>", and the
// caller's own process asks `proxy-wait <ticket>` every 150 ms until a final answer, which comes wrapped (HostedCalls.ForPoll).
// This book is the same contract for a reply this PC itself completes later: Open takes the Later task and gives the Pending
// answer, Poll answers `proxy-wait` for its tickets and says None for any other, which then goes to the hosted book.
//
// Thread-safe (proxy-wait is answered off the UI thread). A ticket is forgotten a minute after its answer was taken or due.
public sealed class LaterReplies(Func<DateTimeOffset> now)
{
    // How long a resolved or overdue ticket is kept, for a caller whose poll crossed the answer.
    static readonly TimeSpan Kept = TimeSpan.FromMinutes(1);

    sealed record Waiting(Task<ControlReply> Reply, DateTimeOffset Deadline);

    readonly object gate = new();
    ImmutableDictionary<Guid, Waiting> waiting = ImmutableDictionary<Guid, Waiting>.Empty;

    public LaterReplies() : this(() => DateTimeOffset.UtcNow)
    {
    }

    /// <summary>A ticket for <paramref name="reply"/>, answered by Poll until <paramref name="budget"/> from now; the Pending answer to send.</summary>
    public ControlReply Open(Task<ControlReply> reply, TimeSpan budget)
    {
        var id = Guid.NewGuid();
        lock (gate)
        {
            Prune();
            waiting = waiting.SetItem(id, new Waiting(reply, now() + budget));
        }
        return Pending(id, budget);
    }

    /// <summary>
    /// `proxy-wait <ticket>` for one of this book's tickets, as the pipe sends it (final answers wrapped by HostedCalls.ForPoll);
    /// None for a ticket this book does not hold, which is the hosted book's to answer.
    /// </summary>
    public Maybe<ControlReply> Poll(string ticket)
    {
        if (!Guid.TryParse(ticket, out var id)) return Maybe<ControlReply>.None;
        lock (gate)
        {
            Prune();
            if (!waiting.TryGetValue(id, out var w)) return Maybe<ControlReply>.None;
            if (w.Reply.IsCompletedSuccessfully) return HostedCalls.ForPoll(w.Reply.Result);
            if (w.Reply.IsCompleted)
                return HostedCalls.ForPoll(ControlReply.Fail($"Deskbar failed while answering: {w.Reply.Exception?.GetBaseException().Message ?? "cancelled"}"));
            var left = w.Deadline - now();
            return left > TimeSpan.Zero
                ? Pending(id, left)
                : HostedCalls.ForPoll(ControlReply.Fail("Deskbar did not answer in time. The command may still go on: check the task's thread."));
        }
    }

    // "<ticket> <ms left>", as HostedCalls words it, so ControlClient reads both the same way.
    static ControlReply Pending(Guid id, TimeSpan left) =>
        new(ControlReply.Pending, string.Create(CultureInfo.InvariantCulture, $"{id:N} {Math.Max(0, (long)left.TotalMilliseconds)}"));

    void Prune() =>
        waiting = waiting.RemoveRange(waiting.Where(p => now() - p.Value.Deadline > Kept).Select(p => p.Key));
}
