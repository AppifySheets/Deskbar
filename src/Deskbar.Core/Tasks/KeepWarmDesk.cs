using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHERE THE HOOKS AND THE KEEP-WARM CALL MEET (task c7626c04; KeepWarm has the rules). A keep-warm round is a real turn,
// and Deskbar's hooks run on it like on any other, so they must recognise it and stay out of its way: no briefing added
// to the context, nothing delivered, no reply counted, no question settled or set aside, no status changed (the design's
// "Mechanics"). ClaudeSessions makes the call and says so here (Begin, End); RemoteControl.ClaudeHook asks here on every
// hook and tells what it heard (Prompted, RealTurn, Stopped); ClaudeSessions hears the reply (Replied) and stops a
// resumed session after it.
//
// HOW A HOOK IS KNOWN TO BE A ROUND'S:
//   * SessionStart has no prompt. It is the round's when its session id is the one being resumed for it, or when it is a
//     "fork" in that session's folder while the round's copy is not known yet (a resume often brings the conversation up
//     under a new id, ClaudeSessions.NoteCopy). Only one round is ever under way, and only for a few seconds before its
//     prompt, so another fork in that folder in that moment is unlikely; it would only start without its briefing.
//   * UserPromptSubmit carries the marked message (SessionBriefing.OnlyKeepWarm): that session's turn is a round from
//     here until its next other prompt. A marked prompt under an id the round did not resume is the copy, learned here.
//   * Stop and Notification come during or after that turn, so they are the round's while the turn mark stands.
//
// Touched on the UI thread only (pipe requests and ClaudeSessions both run there); immutable values swapped in place keep
// a stray reader safe anyway.
public sealed class KeepWarmDesk
{
    /// <summary>
    /// A round under way: its task and session, the session's folder, whether it was RESUMED for the round (then Deskbar
    /// stops it after the reply, so its waiter is held back) or reached through its live waiter's inbox, when it was
    /// issued, and the copy's id once one is known.
    /// </summary>
    public sealed record Call(Guid TaskId, string SessionId, string Folder, bool Resumed, DateTimeOffset IssuedAt)
    {
        public Maybe<string> Copy { get; init; } = Maybe<string>.None;

        /// <summary>Whether a session id is this round's: the session itself, or its copy (by full id or short id).</summary>
        public bool Names(string sessionId) =>
            sessionId == SessionId || Copy.Map(copy => sessionId.StartsWith(copy, StringComparison.OrdinalIgnoreCase)).GetValueOrDefault(false);
    }

    Maybe<Call> inFlight = Maybe<Call>.None;

    // The sessions whose current turn is a round, and whether that round resumed them (KeepWarmDesk.HoldsWaiter).
    ImmutableDictionary<string, bool> turns = ImmutableDictionary<string, bool>.Empty;

    readonly Subject<string> replied = new();

    /// <summary>The round under way, if any.</summary>
    public Maybe<Call> InFlight => inFlight;

    /// <summary>The session ids whose round's turn ended (its Stop hook), in the order heard. Pulses on the UI thread.</summary>
    public IObservable<string> Replied => replied.AsObservable();

    /// <summary>What `keep-warm status` reports, as ClaudeSessions last worked it out.</summary>
    public KeepWarmStatus Status { get; set; } = KeepWarmStatus.Empty;

    /// <summary>A round is issued (ClaudeSessions), before its resume runs or its message goes into the inbox.</summary>
    public void Begin(Call call) => inFlight = call;

    /// <summary>The round under way learned its copy's id (from what the resume printed, or from its marked prompt).</summary>
    public void LearnCopy(string copyId) =>
        inFlight = inFlight.Map(call => call.SessionId == copyId ? call : call with { Copy = copyId });

    /// <summary>The round is over (replied and stopped, or given up on).</summary>
    public void End() => inFlight = Maybe<Call>.None;

    /// <summary>
    /// Whether a SessionStart is the round's (see the header): its id is the resumed session's or the copy's, or it is a
    /// fork in the resumed session's folder while no copy is known.
    /// </summary>
    public bool Starting(string sessionId, Maybe<string> source, string? folder, Func<string, string, bool> sameFolder) =>
        inFlight.Map(call => call.Resumed
                && (call.Names(sessionId)
                    || (call.Copy.HasNoValue && source.Map(s => s == "fork").GetValueOrDefault(false)
                        && folder is not null && sameFolder(call.Folder, folder))))
            .GetValueOrDefault(false);

    /// <summary>
    /// A marked prompt (SessionBriefing.OnlyKeepWarm) in this session: its turn is a round. Under an id the round did not
    /// resume, it is the round's copy.
    /// </summary>
    public void Prompted(string sessionId)
    {
        if (inFlight is { HasValue: true, Value: { Resumed: true, Copy.HasValue: false } call } && call.SessionId != sessionId) LearnCopy(sessionId);
        var resumed = inFlight.Map(call => call.Resumed && call.Names(sessionId)).GetValueOrDefault(false);
        turns = turns.SetItem(sessionId, resumed);
    }

    /// <summary>
    /// The session's current turn is a round, marked without its prompt: after a restart, for a session that was resumed
    /// for a round still under way (KeepWarmSaved), so its Stop and waiter are the round's while Deskbar stops it.
    /// </summary>
    public void MarkTurn(string sessionId, bool resumed) => turns = turns.SetItem(sessionId, resumed);

    /// <summary>Any other prompt in this session: its turn is real work again.</summary>
    public void RealTurn(string sessionId) => turns = turns.Remove(sessionId);

    /// <summary>Whether this session's current turn is a round (its Stop and Notification hooks are the round's).</summary>
    public bool InTurn(string sessionId) => turns.ContainsKey(sessionId);

    /// <summary>
    /// Whether the session's comment waiter must not register (RemoteControl.ClaudeWait): its round resumed it, so Deskbar
    /// stops it after the reply, and a waiter would first hand it whatever waits in its inbox, which is work the cap holds.
    /// </summary>
    public bool HoldsWaiter(string sessionId) => turns.TryGetValue(sessionId, out var resumed) && resumed;

    /// <summary>
    /// Whether a session is in a round right now, its turn or its call: a dialog question's placement on its task is not
    /// settled by the round's line in the transcript (RemoteControl.SettlePrompts).
    /// </summary>
    public bool Touches(string sessionId) => InTurn(sessionId) || inFlight.Map(call => call.Names(sessionId)).GetValueOrDefault(false);

    /// <summary>
    /// Whether the keeper must not adopt a new session in this folder now (review of the branch): a resumed round is under
    /// way there, and the copy its resume may start is the round's, claimed for its task once the round knows it
    /// (LearnCopy, NoteCopy). Adopted first, it would become a task of its own. Ends with the round.
    /// </summary>
    public bool HoldsAdoptionIn(string folder, Func<string, string, bool> sameFolder) =>
        inFlight.Map(call => call.Resumed && sameFolder(call.Folder, folder)).GetValueOrDefault(false);

    /// <summary>The Stop hook of a round's turn: the reply is in, told on <see cref="Replied"/>.</summary>
    public void Stopped(string sessionId)
    {
        if (InTurn(sessionId)) replied.OnNext(sessionId);
    }
}

/// <summary>`keep-warm status`: the sessions kept warm and what the rounds wrote this five-hour window.</summary>
public sealed record KeepWarmStatus(IReadOnlyList<KeepWarmStatus.Kept> Sessions, double SpentThisWindow, DateTimeOffset WindowStart)
{
    public static readonly KeepWarmStatus Empty = new([], 0, DateTimeOffset.MinValue);

    /// <summary>
    /// One session kept warm: its task, its context, when its next round is due, how many rounds it has had since it
    /// began waiting and what they cost, and why it waits (asked, or held behind the cap).
    /// </summary>
    public sealed record Kept(Guid TaskId, string Title, string SessionId, long Context, DateTimeOffset NextAt, int Rounds, double Spent, string Why);
}
