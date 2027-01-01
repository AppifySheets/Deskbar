using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Remote;

// THE CLIENT'S ACTS ON HOSTED SESSIONS, BOTH ENDS' BOOKKEEPING (remote sessions step 5, part A; design
// docs/superpowers/specs/2026-12-07-remote-sessions-design.md, "Task to session").
//
// A comment, a stop or an end the client wants done to a session the server runs crosses as a HostedAct and comes back as
// a HostedActDone. The link can drop either message, and the PC at either end can sleep or restart, so:
//   * the CLIENT keeps every act it sent until its answer comes (HostedActQueue), sends it again every Resend while the
//     server is connected, and keeps it across a restart of its own (the app saves the queue beside state.json). An act
//     with no answer after GiveUp is dropped and said on the task, so a comment never waits in silence for ever;
//   * the SERVER remembers what it did for each act id it saw (HostedActLedger), so a repeat of an act it already carried
//     out gets the same answer again instead of a second delivery, and a repeat that arrives while the first is still
//     being carried out gets nothing (the first one's answer is on its way).
// Both are pure or self-locked and tested in Deskbar.Core.Tests; the App holds one of each and does the sending.

// One act the client sent and has no answer for. Server: the paired server that runs the session. Comments: the user's
// comments the act carries, marked Sent or Read once the answer says where they went (none for Deskbar's own messages, a
// stop or an end). Queued: when it was first queued, for GiveUp. NextSend: when to send it (again).
public sealed record PendingAct(HostedAct Act, Guid Server, ValueList<Guid> Comments, DateTimeOffset Queued, DateTimeOffset NextSend)
{
    // Part B: the delivery's WakeReason by name, for the wake ledger once the server has delivered it. None for a stop or an
    // end, and in a file an older build wrote.
    public string? Reason { get; init; }
}

public sealed record HostedActQueue(ValueList<PendingAct> Pending)
{
    public static readonly HostedActQueue Empty = new([]);

    // How long to wait for an answer before sending an act again. The server answers within seconds (a resume is the
    // slowest road, under a minute), so this only matters when a message was lost.
    public static readonly TimeSpan Resend = TimeSpan.FromMinutes(1);

    // How long an act may wait for its server at all. A comment two days old is not one to deliver any more: it is said
    // on the task as not sent, and the user can comment again.
    public static readonly TimeSpan GiveUp = TimeSpan.FromDays(2);

    public HostedActQueue With(PendingAct act) => new(Pending.Where(p => p.Act.Id != act.Act.Id).Append(act).ToValueList());

    // The act an answer is for, taken out of the queue; none for an answer to an act this client no longer waits for.
    public (HostedActQueue Queue, Maybe<PendingAct> Act) Answered(Guid id) =>
        Pending.FirstOrDefault(p => p.Act.Id == id) is { } found
            ? (new HostedActQueue(Pending.Where(p => p.Act.Id != id).ToValueList()), found)
            : (this, Maybe<PendingAct>.None);

    // The acts to send now, oldest first: due, and for a server that can take them (connected, and offering HostedActs).
    public IReadOnlyList<PendingAct> Due(DateTimeOffset now, Func<Guid, bool> takes) =>
        Pending.Where(p => p.NextSend <= now && takes(p.Server)).OrderBy(p => p.Queued).ToList();

    // The acts just sent wait Resend for their answer before going again.
    public HostedActQueue Sent(IReadOnlyCollection<Guid> ids, DateTimeOffset now) =>
        new(Pending.Select(p => ids.Contains(p.Act.Id) ? p with { NextSend = now + Resend } : p).ToValueList());

    // The acts that waited past GiveUp, taken out of the queue for the caller to say so on their tasks.
    public (HostedActQueue Queue, IReadOnlyList<PendingAct> Expired) Expire(DateTimeOffset now) =>
        (new HostedActQueue(Pending.Where(p => now - p.Queued <= GiveUp).ToValueList()),
            Pending.Where(p => now - p.Queued > GiveUp).ToList());

    // Whether an act of this kind for this session is already waiting: a second Stop pressed while the first waits for a
    // sleeping server need not queue a second stop.
    public bool Waits(string sessionId, string kind) => Pending.Any(p => p.Act.SessionId == sessionId && p.Act.Kind == kind);

    // Whether a deploy check for this session is already waiting (Deskbar task f75b93a4). DeployWaits sends another every
    // two hours until the wake ledger shows one arrived, and that entry comes only with the server's answer: a server asleep
    // overnight would otherwise get one check for each try when it wakes. The one waiting says all the next would.
    public bool DeployCheckWaits(string sessionId) =>
        Pending.Any(p => p.Act.SessionId == sessionId && p.Reason == nameof(WakeReason.DeployCheck));

    // ---- a comment for a PC that stays away continues on this one (Deskbar task b7135fd2) ----
    //
    // Petre, 2026-12-15, under "the other PC is not connected; the comment goes as soon as it is": "other pc not connected
    // means that the session should start or continue on this pc". A comment used to wait up to GiveUp (two days) for a
    // server that was asleep or switched off, and the task with it. Now a comment of HIS whose server has been away
    // AwayBeforeHere is handed to this PC instead: the session resumes here from its mirrored conversation
    // (SessionMover.ContinueHere) with the comment as its prompt.

    // How long a server must have been out of reach before its comments continue here. A dropped link redials within a
    // minute (LinkTimings: silence limit 60 s, redial ceiling 60 s), so three minutes tells a blip from a PC that is gone.
    public static readonly TimeSpan AwayBeforeHere = TimeSpan.FromMinutes(3);

    /// <summary>
    /// The comments to continue on this PC (see above), oldest first. Only:
    ///   * comments that carry the user's own comments (Deskbar's own messages, stops and ends do not start a hand-over);
    ///   * sent or not: one sent once whose answer never came may have reached the server's copy, but that copy is ended
    ///     once the server is back (review finding 2), so whatever it got there is lost unless it comes here too;
    ///   * for a server not connected now (<paramref name="connected"/> no) and away AwayBeforeHere: counted from when it was
    ///     last heard (<paramref name="lastSeen"/>, kept across a dropped link), or from when the act was queued when this
    ///     PC has not heard it since it started.
    /// </summary>
    public IReadOnlyList<PendingAct> AwayTooLong(DateTimeOffset now, Func<Guid, bool> connected, Func<Guid, DateTimeOffset?> lastSeen) =>
        Pending.Where(p => p.Act.Kind == HostedActKind.Comment && p.Comments.Count > 0
                           && !connected(p.Server) && now - (lastSeen(p.Server) ?? p.Queued) >= AwayBeforeHere)
            .OrderBy(p => p.Queued)
            .ToList();

    // The queue without these acts: the ones handed to this PC.
    public HostedActQueue Without(IReadOnlyCollection<Guid> ids) => new(Pending.Where(p => !ids.Contains(p.Act.Id)).ToValueList());
}

// What the server knows of an act id (HostedActLedger.Begin).
public abstract record ActSeen
{
    // Never seen: carry it out, then Finish it.
    public sealed record New : ActSeen;
    // Being carried out now: say nothing, the first one's answer will go.
    public sealed record Running : ActSeen;
    // Carried out already: send this answer again.
    public sealed record Done(HostedActDone Answer) : ActSeen;
}

// The server's memory of acts, by id. In memory only: after a restart of the server's Deskbar a repeat of an act it carried
// out just before is carried out again. That costs at most a comment delivered twice, once, and is said in the PR, rather
// than a file written on every act.
public sealed class HostedActLedger
{
    // Enough answers for every act a client could resend within a day of busy work; the oldest are forgotten first.
    public const int Keep = 500;

    readonly object gate = new();
    ImmutableHashSet<Guid> running = ImmutableHashSet<Guid>.Empty;
    ImmutableDictionary<Guid, HostedActDone> answers = ImmutableDictionary<Guid, HostedActDone>.Empty;
    ImmutableQueue<Guid> order = ImmutableQueue<Guid>.Empty;

    public ActSeen Begin(Guid id)
    {
        lock (gate)
        {
            if (answers.TryGetValue(id, out var answer)) return new ActSeen.Done(answer);
            if (running.Contains(id)) return new ActSeen.Running();
            running = running.Add(id);
            return new ActSeen.New();
        }
    }

    public void Finish(HostedActDone answer)
    {
        lock (gate)
        {
            running = running.Remove(answer.Id);
            answers = answers.SetItem(answer.Id, answer);
            order = order.Enqueue(answer.Id);
            while (answers.Count > Keep)
            {
                order = order.Dequeue(out var oldest);
                answers = answers.Remove(oldest);
            }
        }
    }
}
