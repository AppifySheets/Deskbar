using System.Globalization;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A SESSION THAT ASKED TO MOVE ONCE ITS TURN ENDS IS NOT WOKEN ON THE MACHINE IT LEAVES (Deskbar-reports #140, #141, #142).
//
// A session on a server that needs the PC keeping the task list runs `task restart <id> --on here --after-turn`. That PC
// queues the move and makes it once the session's turn has ended (SessionMover.RestartAfterTurn polls every 5 s). Measured
// in the transcript of the session behind report #140 on 2026-12-17: its turn ended at 17:32:42, and in the same second the
// Stop's waiter on the server woke it again with a comment ("anbuild it") that had reached the server before the move was
// queued (the mid-turn file, folded into the inbox when the Stop's waiter registered). The poll saw a session in a turn
// once more, so that next turn ran on the server, and the session concluded the move had failed and filed the reports. The
// move only went once that extra turn ended, 1 min 43 s later.
//
// So the server marks the session as leaving when the PC keeping its task tells it the move is queued
// (HostedActKind.HoldForMove), and while the mark stands a waiter of the session does not claim its inbox: the words wait
// for the move. The leave act sends a COPY of them (UnreadCopy) and they travel with the session in its resume message
// (HostedActDone.Unread). The originals stay here until the client, its move done, says ForgetUnread: a move that fails
// after the leave (no transcript, an upload that broke, an answer lost on the link) leaves them where a resume here reads
// them, as before.
//
// The hold is bounded twice, so a move that never comes cannot strand the words:
//   * the mark lasts LeavingLasts from when it was written (the longest the queue waits for a turn to end, 30 min, plus a
//     margin), and
//   * a waiter holds back for at most LeaveGrace from the later of the mark and its own registration. The waiter that
//     matters registers at the Stop of the turn the session ends, and the move begins within a poll of that; its leave act
//     ends the session (and with it the hold) well inside LeaveGrace. A move refused at that point (its folder gone, the
//     server's work refusal) leaves the session where it is, and its waiter hands the words over once LeaveGrace is up, as
//     it did before this existed.
// The mark goes when the session leaves (the leave act's End), and when the client drops the queued move or the move fails
// (HostedActKind.ReleaseHold), so a later Stop of a session that stayed is not held for nothing.
public sealed partial class CommentInbox
{
    /// <summary>How long a leaving mark stands at most: the move queue's own limit (30 min) and a margin.</summary>
    public static readonly TimeSpan LeavingLasts = TimeSpan.FromMinutes(35);

    /// <summary>How long a waiter holds back for a queued move at most, from the later of the mark and its registration.</summary>
    public static readonly TimeSpan LeaveGrace = TimeSpan.FromMinutes(2);

    // "<session id>.leaving", holding when the mark was written in milliseconds since 1970. The hold's watcher sees it too
    // ("<session>.*"), so a mark written while a waiter looks is read at that waiter's next look.
    const string LeavingExtension = ".leaving";

    string LeavingPath(string name) => Path.Combine(folder, name + LeavingExtension);

    /// <summary>Marks the session as leaving this machine once its turn ends (see the header).</summary>
    public Result MarkLeaving(string sessionId) =>
        Named(sessionId).Bind(name => Result.Try(() =>
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(LeavingPath(name), now().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
        }, e => $"The session could not be marked as leaving: {e.Message}"));

    /// <summary>The leaving mark removed: the session left, or its move is off.</summary>
    public void Unmark(string sessionId) =>
        Named(sessionId).Tap(name => Result.Try(() => File.Delete(LeavingPath(name))));

    /// <summary>
    /// A copy of the words waiting unread for the session (see the header), oldest first, without the wake-echo request;
    /// none when nothing waits. Nothing is deleted: claims left behind and the mid-turn file are moved into the inbox
    /// (RestoreClaims, Fold), which only puts them where a later reader looks.
    /// </summary>
    public Maybe<string> UnreadCopy(string sessionId) =>
        Named(sessionId).Map(name =>
            {
                Result.Try(() => RestoreClaims(name));
                Fold(name);
                return SharedRead(InboxPath(name)).Map(WakeEcho.Without).Where(text => text.Trim().Length > 0);
            })
            .GetValueOrDefault(Maybe<string>.None);

    /// <summary>Whether a waiter registered at <paramref name="generation"/> holds back from the inbox now (see the header).</summary>
    public bool HeldForMove(string sessionId, long generation) =>
        Named(sessionId).Map(name => HeldForMove(name, generation, now())).GetValueOrDefault(false);

    // Read SHARED, as the gen file is: the hold looks on every change, a mark's write among them.
    bool HeldForMove(string name, long generation, DateTimeOffset at) =>
        SharedRead(LeavingPath(name))
            .Bind(text => long.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var ms) ? Maybe.From(ms) : Maybe<long>.None)
            .Map(marked => HoldsBack(marked, generation, at.ToUnixTimeMilliseconds()))
            .GetValueOrDefault(false);

    /// <summary>The rule itself, in milliseconds since 1970 (pure, for the tests): the mark is young enough, and the later
    /// of the mark and the waiter's registration is less than LeaveGrace ago.</summary>
    public static bool HoldsBack(long marked, long generation, long at) =>
        at - marked < (long)LeavingLasts.TotalMilliseconds
        && at - Math.Max(marked, generation) < (long)LeaveGrace.TotalMilliseconds;
}
