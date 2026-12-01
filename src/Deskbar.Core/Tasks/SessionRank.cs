namespace Deskbar.Core.Tasks;

// WHICH OF A TASK'S SESSIONS IS "THE" SESSION when more than one is live (Deskbar task 34de1617, Deskbar #868).
//
// A task's comment goes to one session (CommentWake.PlanFor), its Open Claude opens one (TaskViews.SessionToGoTo) and its
// page follows one transcript (ClaudeChatSource.Choose). All three used to pick "running first, then the newest joined".
// That breaks as soon as a second session joins a task that already has a live one. Measured on a colleague's machine on
// 2026-12-01: the WEB-653 task's session asked a question at 14:24 from its terminal, then at 14:49 a new VS Code session
// started in the same worktree (about other work, "web-653 purchase form") and joined the same task. The user's two
// answers at 14:53 went into the NEW session's inbox, which nothing read (it had no waiter yet), while the terminal that
// asked the question never heard them; and Open Claude on the task now pointed at the VS Code session, so "the terminal
// isn't opening" (Deskbar-reports #17 and #18).
//
// So among LIVE sessions (the first key a caller sorts by: live, or listed running), the one that LAST WROTE ON THE TASK'S THREAD
// comes first: its latest ask or comment (TaskComment.SessionId names the session; Deskbar's and the manager's lines carry
// reserved authors that are no session's id, so they never count). That is the session the user is answering, and the one
// whose terminal they are watching. A session that never wrote on the thread ranks after every one that did, however
// recently it joined, since joining alone is not talking to the user. Ties and sessions that never wrote keep the old
// order, newest joined first, so a task with one session, or with only one that ever wrote, gets the same answer as before.
public static class SessionRank
{
    /// <summary>When each session last wrote on the thread (an ask or a comment), for the sessions that did.</summary>
    public static IReadOnlyDictionary<string, DateTimeOffset> LastWords(IReadOnlyList<TaskComment> comments) =>
        comments.Where(comment => comment.SessionId.HasValue)
            .GroupBy(comment => comment.SessionId.Value)
            .ToDictionary(group => group.Key, group => group.Max(comment => comment.At));

    /// <summary>
    /// The sessions ordered by the caller's first key, then the latest word on the thread (none ranks last), then the
    /// newest joined: the rule in the header.
    /// </summary>
    public static IOrderedEnumerable<TaskSession> ThenByLastWord(this IOrderedEnumerable<TaskSession> ordered, IReadOnlyList<TaskComment> comments) =>
        ordered.ThenByLastWord(session => session, session => session.IsLive, comments);

    /// <summary>
    /// The same rule over items that each carry a session (ClaudeChatSource.Choose ranks sessions with their listed states),
    /// with <paramref name="live"/> saying which of them count as running there.
    /// </summary>
    // ONLY A LIVE SESSION'S WORD COUNTS (review of the branch). Among ENDED sessions the newest joined stays first, as before:
    // there a later entry is a continuation of an earlier one, and the earlier one's word is stale. A resumed copy under a
    // new id joins the task and may never write (an identical question asked again writes no new comment), and a session
    // /clear replaced wrote before it was replaced while its successor may not have; ranking the old word first there
    // would resume the conversation that was carried on, or cleared, elsewhere. The measured bug is two LIVE sessions.
    public static IOrderedEnumerable<T> ThenByLastWord<T>(this IOrderedEnumerable<T> ordered, Func<T, TaskSession> sessionOf, Func<T, bool> live,
        IReadOnlyList<TaskComment> comments)
    {
        // Read once per call, not once per comparison: the bar asks this for every task line on each rebuild.
        var words = LastWords(comments);
        // NOR DOES A REPLACED SESSION'S WORD. /clear (or a model switch's copy) carried that conversation on under another
        // id, so its old ask is the copy's history, not a claim on the task, even when a session list shows the old id
        // running again and so live (JsonTaskStoreTests, "fields this build does not know": a replaced s1 that asked
        // "Started" came back live and took the click from its copy, which had not written yet). CommentWake and
        // ClaudeChatSource leave replaced sessions out altogether; here they keep their place, just without the word.
        return ordered.ThenByDescending(item => live(item) && !sessionOf(item).Replaced && words.TryGetValue(sessionOf(item).Id, out var at)
                ? at
                : DateTimeOffset.MinValue)
            .ThenByDescending(item => sessionOf(item).Joined);
    }
}
