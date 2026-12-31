using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpFunctionalExtensions;
using Deskbar.Core.Persistence;

namespace Deskbar.Core.Tasks;

// tasks.json, beside state.json and time.json. Written and read through DurableFile for the same reason as they
// are: neither a crash mid-write nor a restart may destroy what was already written down. Design:
// docs/superpowers/specs/2026-11-22-tasks-board-design.md ("Calls made in the conversation that the builder should
// keep": the migration), with the persistence rules of 2026-11-19-tasks-in-the-bar-design.md kept.
//
// VERSIONS. The file is `{"version":2,"tasks":[...]}`. A file with no `version` is version 1, the timer build's
// (PR #356), and is MIGRATED on load: a live task (running or open) becomes a Backlog note on the same workspace, a
// done one becomes Closed, and timers and their history are dropped; there are no sessions or comments to bring.
// Raised, the sort key, is the task's Created. The version 1 file is KEPT beside the new one as tasks.json.v1, with
// its original bytes, so nothing the timer build wrote is lost to the migration. That copy is made by the first Save
// after a version 1 Load, not by the Load itself: until something is saved, tasks.json is still the version 1 file
// and needs no copy. It is made once; an existing tasks.json.v1 is never overwritten. A version above 2 (a newer
// build) is read as version 2, tolerating what it does not know, rather than failing the whole file.
//
// THE FLAGS AND THE ORDER (Task 12, Rulings 24, 25 and 28). `important`, `urgent` and `rank` are optional fields of
// version 2, not a version 3: an older version 2 build reads the file and ignores them, and drops them on its next save.
// That costs the order and the flags (every task falls back to quadrant IV, in the Raised order FallbackRank gives),
// never a task. A missing flag is off. A missing rank is derived ONCE, on load, from the
// order the bar showed before ranks existed (Waiting on you, then Done, then the rest, each latest raised first;
// FallbackRank), so the first start of this build moves no line, and the first save writes the ranks down.
//
// THE GOAL (goals plan, Task 2; docs/superpowers/specs/2026-11-22-goals-planner-design.md). `goalId` is an optional
// field of version 2 too, a Guid or null, the goal the task counts toward. A missing one is no goal. An older version 2
// build reads the file, ignores it and drops it on its next save, which costs the links and never a task. That same
// risk is why the goals themselves are in a file of their own, goals.json (spec, "Calls made in writing this up"): an
// older build put back by the updater never touches it, so at worst the links go and the goals stay.
//
// THE PARENT (subtasks, docs/superpowers/specs/2026-11-24-subtasks-design.md). `parentId` is an optional field of version
// 2, a Guid or null, the task this one is a subtask of. A missing one is no parent. An older version 2 build ignores it
// and drops it on its next save, which costs the links and never a task, as with `goalId`.
//
// TASK LINKS (docs/superpowers/specs/2026-11-25-task-links-design.md). `duplicateOf` (a Guid or null) and `related` (an
// array of Guids, null for none) are optional fields of version 2 as well; an older build drops them on its next save,
// which costs the links and never a task.
//
// THE ASSIGNEE (Ruling 57). `assignee` is an optional object of version 2 too, `{"kind":"me|claude|colleague","id":..,"name":..}`,
// so no version bump. A missing or unreadable one is DERIVED on load (Assignee.DerivedFor): a task with sessions that is
// in progress or in the backlog goes to Claude, everything else to Petre. An older build ignores the field and drops it
// on its next save, which costs the assignments and never a task.
//
// SETTLED COMMENTS (Ruling 62). A comment's optional `settled` time, null for none, in version 2 as well; an older build drops
// it on its next save, which costs the folding and never a comment.
//
// THE DESCRIPTION (Ruling 58). `description` is an optional string of version 2 as well, Petre's own markdown under the
// title; missing or null reads as none, and none is written as null, so a file without descriptions is unchanged. An
// older build ignores it and drops it on its next save, which costs the text and never a task.
//
// RECURRING TASKS (task 0b78269e, docs/superpowers/specs/2026-11-26-recurring-tasks-design.md). `repeat`, an object
// `{"schedule":"<canonical text>","model":"...","folder":"..."}`, and `nextRun`, a UTC time, are optional fields of version 2
// as well, both left out of the file for a task that does not repeat. Read tolerantly: anything but an object of strings
// reads as no repeat, and so does a schedule that does not parse, a model `claude` would not take or a blank folder, so one
// hand edit never fails the file or invents a schedule; an unreadable `nextRun` reads as none. Still version 2; an older
// build drops them on its next save, which costs the schedule and never a task.
//
// THE ANSWER OPTIONS (the inbox's answer buttons). `questionOptions` is an optional array of strings of version 2 as well,
// the answers a session offered with the open question; missing, null or of the wrong type reads as none, and none is not
// written, so a file without any is unchanged. WHY A FILE WITH THEM STILL LOADS IN A BUILD THAT DOES NOT KNOW THEM: the
// reader's JsonSerializerOptions are the Web defaults, which do not disallow unmapped members, so a property no DTO field
// names is skipped whole and never fails the parse (the same way every optional field above reached older builds; a
// test, "A_file_with_an_unknown_field_still_loads", holds the options to that). That older build ignores the list and
// drops it at its next save, which costs the buttons of the one open question, never a task.
//
// The model uses Maybe, which serialises badly, so the file is written from private DTO records: a Maybe becomes a
// nullable field (null means none). Every time is converted to UTC before writing AND after reading, so the file
// means the same on a machine in another time zone, a hand-edited time in local time is still the same instant,
// and a later sync can compare UpdatedAt directly.
//
// A status is written by NAME and read tolerantly (TolerantStatusConverter), the way state.json's strip items are
// (KnownNamesOnlyConverter): a name a newer build added reads as Backlog instead of failing the whole file, because
// a failed parse is what makes the file unreadable, and an unreadable file is what the next paragraph has to rescue.
//
// AN UNREADABLE FILE IS KEPT, NEVER SAVED OVER. When tasks.json and its previous copy are both unreadable, Load fails
// and the service starts from an empty board; the next save would then replace tasks.json and the one after it would
// rotate that over tasks.json.previous, so two clicks would destroy both. So a failed Load moves the unreadable files
// aside as `<name>.<yyyyMMdd-HHmmss>.bak` before anything can be saved (DurableFile.KeepAside, shared with goals.json
// since the goals planner). That happens HERE, inside Load, rather than as
// a Quarantine() the service calls, because ITaskStore is the seam a cloud store replaces (see ITaskStore) and must
// stay its two members: only a store made of files has files to move aside.
//
// `trace` hears what goes wrong without failing anything: today only a .v1 copy that could not be written (KeepVersion1).
//
// `write` puts the serialized text on the disk, as for state.json (JsonPersistenceStore): null is DurableFile.Write,
// synchronous; the app passes DeferredWrites.Write so the flush happens off the UI thread.
public sealed class JsonTaskStore(string baseDirectory, Action<string>? trace = null, Action<string, string>? write = null) : ITaskStore
{
    const int CurrentVersion = 2;

    static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new TolerantStatusConverter() },
    };

    // --- version 2, what this build writes ---
    // Text fields are nullable because a hand-edited file can say `"title": null`; FromDto makes that "". A missing
    // Raised reads as Created, missing lists as empty, a missing status as Backlog (the enum's default).

    // ReplacedAt: TaskSession.ReplacedAt (Ruling 19, /clear). Left out of the file when there is none, so a file
    // written before it existed and one written now read the same way, and every ordinary session stays as short as it
    // was. Still version 2.
    sealed record SessionDto(string? Id, string? Folder, DateTimeOffset Joined, DateTimeOffset? Ended,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ReplacedAt = null,
        // FirstJoined: TaskSession.FirstJoined (task b0fd7957), when a session that rejoined the task first joined it. Left
        // out unless set, like ReplacedAt; an older build drops it, which only blurs whose calls some of them were.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? FirstJoined = null,
        // StoppedTurn: TaskSession.StoppedTurn (task e58a63c4), the transcript id of the turn the Stop button ended. Left
        // out unless set, like ReplacedAt; an older build drops it, and its next resume of that session may then tell it
        // to continue the stopped turn, as every build did before the button existed.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? StoppedTurn = null,
        // EndedByUser: TaskSession.EndedByUserAt (Deskbar-reports #32), when the user ended the session with End. Left out
        // unless set, like ReplacedAt; an older build drops it, and its keeper may then resume a session the user ended.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? EndedByUser = null,
        // MovedAt: TaskSession.MovedAt (Deskbar task 7aeaa377), when the session joined another task and left this one.
        // Left out unless set, like ReplacedAt; an older build drops it, and the next load marks the entry again from the
        // sessions' join times (TaskBoard.WithMovesMarked).
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? MovedAt = null,
        // Host: TaskSession.Host (remote sessions step 3), the paired server's id for a session that runs there. Left out
        // unless set; an older build drops it and then ends the session for not being in its own list.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? Host = null);

    // Asks: TaskComment.Asks (task 968c2216), the question an ask wrote into the thread. Left out of the file unless set,
    // so every other comment is written as before and an older build simply drops it (the comment stays, as a plain one).
    sealed record CommentDto(Guid Id, string? SessionId, DateTimeOffset At, string? Markdown,
        [property: JsonConverter(typeof(TolerantTimeConverter))] DateTimeOffset? Settled = null,
        [property: JsonConverter(typeof(TolerantFlagConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Asks = null,
        // FromClaude: TaskComment.FromClaude, a session's `task comment --from-claude` stored with no session id. Left out
        // unless set; an older build drops it and reads the comment as the user's, as every build did before the flag existed.
        [property: JsonConverter(typeof(TolerantFlagConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? FromClaude = null,
        // OffersMove: TaskComment.OffersMove (Deskbar task bfa53bb3), the workspace Deskbar's move offer names. Left out
        // unless set and read tolerantly, so a value that is no GUID reads as no offer; an older build drops it and keeps the
        // comment as a plain Deskbar line with no buttons.
        [property: JsonConverter(typeof(TolerantGuidConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? OffersMove = null,
        // MovedHere: TaskComment.MovedHere (Deskbar task 19b09bce), Deskbar moved the task itself and OffersMove names where
        // it came from. Left out unless set; an older build drops it and draws the line as an offer to move back there.
        [property: JsonConverter(typeof(TolerantFlagConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? MovedHere = null,
        // Mark and MarkAt: TaskComment.Delivery (Deskbar task 3fa342e8), "held", "sent" or "read" and when. Left out unless
        // set and read tolerantly: a word that is none of the three, or a mark with no time, reads as no mark. An older build
        // drops both and draws the comment with no mark, as it always did.
        [property: JsonConverter(typeof(TolerantStringConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mark = null,
        [property: JsonConverter(typeof(TolerantTimeConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? MarkAt = null);

    sealed record TaskDto(
        Guid Id,
        string? Title,
        Guid? WorkspaceId,
        TaskStatus Status,
        string? StatusLine,
        string? Question,
        DateTimeOffset Created,
        DateTimeOffset UpdatedAt,
        DateTimeOffset? Raised,
        IReadOnlyList<SessionDto>? Sessions,
        IReadOnlyList<CommentDto>? Comments,
        bool? Important = null,
        bool? Urgent = null,
        double? Rank = null,
        Guid? GoalId = null,
        [property: JsonConverter(typeof(TolerantAssigneeConverter))] AssigneeDto? Assignee = null,
        [property: JsonConverter(typeof(TolerantStringConverter))] string? Description = null,
        [property: JsonConverter(typeof(TolerantTimeConverter))] DateTimeOffset? WaitingSince = null,
        // TaskItem.Adopted; missing in a file written before it existed, which reads as false. Still version 2.
        bool? Adopted = null,
        // TaskItem.HandedBack (stalled tasks, spec 2026-11-23-stalled-claude-tasks-design.md): optional, read tolerantly
        // like WaitingSince, so a wrong-typed value reads as not handed back. Still version 2.
        [property: JsonConverter(typeof(TolerantTimeConverter))] DateTimeOffset? HandedBack = null,
        // TaskItem.QuestionSetAside (task 8bd18246): the question Deskbar set aside while Claude works after Petre's reply,
        // or null. Read tolerantly like Description, so a wrong-typed value reads as none. Still version 2.
        [property: JsonConverter(typeof(TolerantStringConverter))] string? QuestionSetAside = null,
        // TaskItem.ParentId (subtasks spec, 2026-11-24-subtasks-design.md): the parent task's id or null. Still version 2.
        Guid? ParentId = null,
        // TaskItem.SnoozedUntil (task 6da8d7eb, snoozing): when a snoozed task comes back, or null. Read tolerantly like
        // HandedBack, so a wrong-typed value reads as awake rather than failing the whole file. Still version 2.
        [property: JsonConverter(typeof(TolerantTimeConverter))] DateTimeOffset? SnoozedUntil = null,
        // TaskItem.Pin (task f41d7857, the pinned block's own order): null in a file written before it existed,
        // which reads as the latest raised on top (FallbackPin), the block's order until then. Still version 2.
        double? Pin = null,
        // TaskItem.StatusLog (task 521d2b07, the task stats): every status change since logging began. Left out of the
        // file while empty, so a task nobody moved stays as short as it was; a file without it reads as no history.
        // Still version 2.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<StatusChangeDto>? StatusLog = null,
        // TaskItem.PullRequests (task e7aa49b1): the pull requests the task's sessions opened, as their URLs. Left out of
        // the file while empty, like StatusLog. Read tolerantly: anything but an array of strings reads as none, and an
        // entry that is not a GitHub pull request link is skipped (FromDto). Still version 2; an older build ignores the
        // field and drops it on its next save, which costs the links and never a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantStringListConverter))]
        IReadOnlyList<string>? PullRequests = null,
        // Task links (2026-11-25-task-links-design.md): TaskItem.DuplicateOf, the original's id or null, and
        // TaskItem.Related, the ids linked from this task or null for none (so a file without links is unchanged).
        // Still version 2.
        Guid? DuplicateOf = null,
        IReadOnlyList<Guid>? Related = null,
        // TaskItem.Deployed (task 8470d176, phase 2): the recorded pull requests reported running where their app is
        // deployed, each as {key, at, note}. Left out of the file while empty, like PullRequests, and read as tolerantly:
        // anything but an array reads as none, and an entry without a key, a time and a note is skipped
        // (TolerantDeployedListConverter). Still version 2; an older build ignores the field and drops it on its next
        // save, which costs the reports (those tasks go back to the hollow ring) and never a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantDeployedListConverter))]
        IReadOnlyList<DeployedDto>? Deployed = null,
        // TaskItem.Repeat and TaskItem.NextRun (task 0b78269e, recurring tasks): the schedule with its model and folder, and
        // when the next run is due. Both left out while none, both read tolerantly (see the header). Still version 2.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantRepeatConverter))]
        RepeatDto? Repeat = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantTimeConverter))]
        DateTimeOffset? NextRun = null,
        // TaskItem.RunDoneAt (Deskbar-reports #216): when a run last finished, or null. Left out while null, and read
        // tolerantly, so a wrong-typed value reads as none. Still version 2.
        [property: JsonConverter(typeof(TolerantTimeConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? RunDoneAt = null,
        // TaskItem.QuestionOptions (the inbox's answer buttons): the answers offered with the open question, as strings. Left
        // out of the file while empty, so a task without any is written as before. Read tolerantly like PullRequests: anything
        // but an array reads as none and a non-string entry is skipped (FromDto then keeps them only with a question). Still
        // version 2: an older build's reader skips a property it does not know (the options never fail the load; see the
        // header), and drops it on its next save, which costs the buttons of one open question and never a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantStringListConverter))]
        IReadOnlyList<string>? QuestionOptions = null,
        // TaskItem.DeployPullRequests (task 1565789d): the task's deploy pull requests as URLs, read like PullRequests; and
        // TaskItem.DeployPullRequestsEnded, the keys of those whose merge or close the session was told. Both left out of
        // the file while empty and read tolerantly. Still version 2: an older build drops them on its next save, which
        // costs the watch of a deploy pull request (the session watches it as before) and never a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantStringListConverter))]
        IReadOnlyList<string>? DeployPullRequests = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantStringListConverter))]
        IReadOnlyList<string>? DeployPullRequestsEnded = null,
        // TaskItem.QuestionIsDeploy (task a87891ca): the question is a deploy hand-over. Written only when true, so a task
        // with a plain question is written as before, and read tolerantly like the other flags. Still version 2: an older
        // build drops it on its next save, which draws one hand-over as a plain question and never costs a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantFlagConverter))]
        bool? QuestionIsDeploy = null,
        // TaskItem.DeployUnknown (task 485ba96b): the session could not check the deploy, why (`deployUnknown`, its reason
        // as the session wrote it) and when (`deployUnknownAt`). Both left out while none and read tolerantly; a reason
        // without a time reads with the task's UpdatedAt, a time without a reason as none. Still version 2: an older build
        // drops them on its next save, which draws the task as "merged, not running yet" again and never costs a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantStringConverter))]
        string? DeployUnknown = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantTimeConverter))]
        DateTimeOffset? DeployUnknownAt = null,
        // TaskItem.Cost (task b0fd7957): what the task's sessions spent, as `cost` holding one part per session
        // (`sessions`), each with its totals and its split by model (`models`) and by local day (`days`). Left out while
        // none and read tolerantly: a cost that does not read at all reads as none, and a part without a session id or a
        // call is dropped; the next transcript scan fills them again while the transcripts last. Still version 2: an older build drops it on its next save, and the scan writes it back while the
        // transcripts last, so what a downgrade costs is the cost of tasks whose transcripts are already gone.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantCostConverter))]
        CostDto? Cost = null,
        // TaskItem.PinnedOnTop (task be98c892, pinned tasks at the top of the Inbox). Written only when true, so a task
        // nobody pinned is written as before, and read tolerantly like the other flags. Still version 2: an older build
        // drops it on its next save, which unpins the task and never costs one.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantFlagConverter))]
        bool? PinnedOnTop = null,
        // TaskItem.DeployRecipe (Deskbar task 30a1e404, deploy recipes): `{"urls":[...],"repository":"owner/name",
        // "setAt":..,"state":"live|matched|dropped","at":..,"note":..}`, `note` the evidence of a match or the reason of a
        // drop. Left out while none and read tolerantly (TolerantRecipeConverter, then RecipeOf): anything that does not
        // read as a whole recipe reads as none, never as a failed file. Still version 2: an older build drops it on its
        // next save, which stops Deskbar checking that deploy (the task's session is then woken as before) and never
        // costs a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantRecipeConverter))]
        DeployRecipeDto? DeployRecipe = null,
        // TaskItem.HandBackAsked (Deskbar task bb52a87a): the hand-back followed an ask its session left unanswered.
        // Written only when true and read tolerantly like the other flags. A hand-back stored without it (every one made
        // before this build) reads as unasked, so its session gets the one ask it never had. Still version 2: an older
        // build drops it on its next save, which costs at most one more ask per went-quiet task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantFlagConverter))]
        bool? HandBackAsked = null,
        // TaskItem.AnsweredInReply: when a session last ended a turn that answered the open question in its reply. Left out
        // while none and read tolerantly like HandedBack, so a wrong-typed value reads as none. Still version 2: an older
        // build drops it on its next save, which draws a question the session answered in its reply as idle again after a
        // restart, and never costs a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantTimeConverter))]
        DateTimeOffset? AnsweredInReply = null,
        // TaskItem.FirstWords (task e487e2e6): the title the user typed before a session renamed the task, or null. Left out
        // while empty and read tolerantly like Description, so a wrong-typed value reads as none. Still version 2: an older
        // build drops it on its next save, which costs the user's words on that page and never a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantStringConverter))]
        string? FirstWords = null,
        // TaskItem.Issues (Deskbar task 4c1efc97, TaskIssues): `[{"url":..,"side":"filed|picked","lastComment":n,
        // "closed":true}]`, `lastComment` left out until the first look and `closed` while open. Left out while none and
        // read tolerantly (TolerantIssueListConverter): an entry without an issue link is dropped, a side that is not
        // "picked" reads as filed, a lastComment that is not a number reads as unlooked-at. Still version 2: an older build
        // drops it on its next save, which stops Deskbar watching those issues and never costs a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantIssueListConverter))]
        IReadOnlyList<IssueDto>? Issues = null,
        // TaskItem.WaitsForSubtasks (Deskbar task a23a93e4): the session's Done was refused for an unfinished subtask.
        // Written only when true and read tolerantly like the other flags. Still version 2: an older build drops it on its
        // next save, which costs at most a stalled ask to that parent's session, or its wake if its last subtask is moved away.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantFlagConverter))]
        bool? WaitsForSubtasks = null,
        // TaskItem.HandedOver (Deskbar task dc117467): the sessions that stood down for the task's holder, written like
        // Sessions and left out of the file while there are none. Still version 2: an older build drops them on its next
        // save, and then could adopt such a session as a task of its own if it still runs.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SessionDto>? HandedOver = null,
        // TaskItem.Batch (Deskbar task efab8102): the task's own session builds its subtasks. Written only when true and
        // read tolerantly like the other flags. Still version 2: an older build drops it on its next save, and its
        // subtasks are then plain subtasks again (their handed-over sessions stay handed over).
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantFlagConverter))]
        bool? Batch = null,
        // TaskItem.MoveOffered (Deskbar task bfa53bb3): Deskbar has offered to move the task to another workspace. Written
        // only when true and read tolerantly like the other flags. Still version 2: an older build drops it on its next
        // save, which costs at most one more offer on that task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantFlagConverter))]
        bool? MoveOffered = null,
        // TaskItem.FixedBy (Deskbar task 29187cc1): the id of the task whose work fixed this one, or null. Written only
        // when set. Still version 2: an older build drops it on its next save, which costs the link and never a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        Guid? FixedBy = null,
        // TaskItem.FiledBySession (Deskbar task 21476d41): a Claude session filed the task from its own work. Written only
        // when true and read tolerantly like the other flags. Still version 2: an older build drops it on its next save,
        // which only lets that task into the Inbox's Recent tab, and never costs a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantFlagConverter))]
        bool? FiledBySession = null,
        // TaskItem.Priority (Deskbar task 861bbb5a, priority tasks skip the start queue). Written only when true and read
        // tolerantly like the other flags. Still version 2: an older build drops it on its next save, which only puts
        // the task back in the queue with the rest, and never costs a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantFlagConverter))]
        bool? Priority = null,
        // TaskItem.CloseWhenFinished (Deskbar task 4283d685, "Close when finished"). Written only when true and read
        // tolerantly like the other flags. Still version 2: an older build drops it on its next save, which only puts
        // the task back in view as an ordinary open task, and never costs a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantFlagConverter))]
        bool? CloseWhenFinished = null,
        // TaskItem.ReopenedByReply (Deskbar task f1168835): when his message reopened a Done task. Written only when set
        // and read tolerantly like SnoozedUntil. Still version 2: an older build drops it on its next save, which only
        // lets the stall rule see the task sooner, and never costs a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantTimeConverter))]
        DateTimeOffset? ReopenedByReply = null,
        // TaskItem.DeployNoticed (Deskbar task c5629563): the keys of the merged pull requests whose deploy the task was
        // told about. Left out of the file while empty and read tolerantly like DeployPullRequestsEnded. Still version 2:
        // an older build drops it on its next save, which costs at most one more deploy notice per pull request, never a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantStringListConverter))]
        IReadOnlyList<string>? DeployNoticed = null,
        // TaskItem.Brief (task-issue design spec): the session's context and decisions text and when it was set. Written
        // only when set. Still version 2: an older build drops it on its next save, which costs the text and never a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        BriefDto? Brief = null,
        // TaskItem.BriefingSync (task-issue design spec, TaskIssueWriter): what was last written to the task's own issue.
        // Written only when set. Still version 2: an older build drops it on its next save, which costs one edit of the
        // issue after the next start (the writer sees no record and writes the body again), never a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        BriefingSyncDto? BriefingSync = null,
        // TaskItem.SortingOut (sort-out session design spec): written only when true. Still version 2: an older build
        // drops it on its next save, which costs the flag and never a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        bool? SortingOut = null,
        // TaskItem.Unclaimed (task-issue button spec): written only when true and read tolerantly like the other flags.
        // Still version 2: an older build drops it on its next save, which only makes Start skip the claim, never costs a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantFlagConverter))]
        bool? Unclaimed = null,
        // TaskItem.StartOn (server-first placement PR 3): the machine, label or "here" the task's sessions start on. Written
        // only when set. Still version 2: an older build drops it on its next save, which only lets the repo's setting
        // place the task's next session, never costs a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? StartOn = null,
        // TaskItem.StartedBy (Deskbar task 2cac9192): the session id that started a helper task's session. Written only
        // when set. Still version 2: an older build drops it on its next save, which turns the helper into an ordinary
        // subtask (Deskbar writes into it again), never costs a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? StartedBy = null,
        // TaskItem.People (Deskbar task 6808d744): the other people on the task, each "login" or "login=Full Name"
        // (TaskPerson.Stored). Written only when there is one; read tolerantly, an entry that is no login dropped. Still
        // version 2: an older build drops it on its next save, which only costs the names on the line until the issue
        // watch's next look writes them back.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantStringListConverter))]
        IReadOnlyList<string>? People = null,
        // TaskItem.Evergreen (Deskbar task 8e5b3ab2, a standing task that is never done). Written only when true and read
        // tolerantly like the other flags. Still version 2: an older build drops it on its next save, which only lets that
        // task be marked done again, and never costs a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantFlagConverter))]
        bool? Evergreen = null,
        // TaskItem.SleepsWithProject (Deskbar task c6dc34b6, snoozing a project): the project whose snooze this task sleeps
        // in, or null. Written only when set. Still version 2: an older build drops it on its next save, which only lets a
        // question wake that one task early, as a task snoozed on its own does, and never costs a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        Guid? SleepsWithProject = null,
        // TaskItem.Opened (Deskbar task acca670c, the Recent tab by his last touch): when Petre last opened the task's
        // page, or null. Written only when set and read tolerantly like SnoozedUntil. Still version 2: an older build drops
        // it on its next save, which only costs the task its place in Recent until he opens it again, never a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantTimeConverter))]
        DateTimeOffset? Opened = null,
        // TaskItem.OwnWorkspace (Deskbar task 683b662c, a task's own workspace): the workspace's id, or null. Written only
        // when set. Still version 2: an older build drops it on its next save, which only leaves the workspace as an
        // ordinary throwaway that goes once emptied, and never costs a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        Guid? OwnWorkspace = null,
        // TaskItem.OwnWorkspaceOfferHidden (Deskbar task 683b662c). Written only when true and read tolerantly like the
        // other flags; an older build drops it, which only lets the offer show again.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(TolerantFlagConverter))]
        bool? OwnWorkspaceOfferHidden = null,
        // TaskItem.FormerIds and TaskItem.SealId (Deskbar-reports #181): the ids this task went by before, and the one whose
        // keep-warm seal it carries. Written only when set. Still version 2: an older build drops them on its next save,
        // which only costs the way from an old id to this task and one ignored keep-warm, never a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<Guid>? FormerIds = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        Guid? SealId = null,
        // TaskItem.SessionLine (Deskbar-reports #203): the line a session last wrote, and whether an earlier run wrote it.
        // Written only when set. Still version 2: an older build drops it on its next save, which only lets a hosted start
        // replace that line, never costs a task.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        SessionLineDto? SessionLine = null);

    // TaskItem.SessionLine as stored.
    sealed record SessionLineDto(string? Text, bool? Carried);

    // TaskItem.Brief as stored.
    sealed record BriefDto(string? Text, DateTimeOffset At);

    // TaskItem.BriefingSync as stored: the hash of title and body written, the title, whether the task was finished, and when.
    sealed record BriefingSyncDto(string? Hash, string? Title, bool? Finished, DateTimeOffset At);

    // TaskItem.Issues as stored (see the field above).
    // Since: when a picked-up issue was picked up (TaskIssue.Since), until its first look counts what came after it.
    // Clicked: TaskIssue.Clicked (final review of PR 2, I1), a click on the Start a Deskbar task button put the thread on
    // the task. Written only when true and read tolerantly like `closed` (anything but true reads as false). Still
    // version 2: an older build drops it on its next save, which makes a clicked pull request answer as its author again.
    // Reviews: TaskIssue.Reviews (task 7e033766), another login's pull request the inbox took for review. Written only when
    // true and read like Clicked; an older build drops it on save, and that pull request answers as its author again.
    // LastReview: TaskIssue.LastReview (Deskbar-reports #109), the newest pull request review a look has passed. Written
    // when set; an older build drops it on save, and the next look then only learns where the reviews stand.
    // Announced: TaskIssue.Announced (Deskbar task ea466083), a session of the task has posted on the thread. Written only
    // when true and read like Clicked; an older build drops it on save, and the session is asked for its opening comment
    // once more on a colleague's issue.
    // LastLineAt and LastLineComment: TaskIssue's mark of a pull request's comments on lines of the code (Deskbar task
    // 384cf3ad). Written when set, like LastReview; an older build drops them on save, and the next look then only learns
    // where those comments stand.
    sealed record IssueDto(string Url, string Side, long? LastComment, bool? Closed, DateTimeOffset? Since = null, bool? Clicked = null,
        bool? Reviews = null, long? LastReview = null, bool? Announced = null, DateTimeOffset? LastLineAt = null, long? LastLineComment = null,
        bool? FinishTold = null, bool? Withdrawn = null, bool? Draft = null, string? Head = null, bool? Requested = null, bool? OwnTask = null,
        bool? HeardClosed = null);

    // TaskItem.DeployRecipe as stored (see the field above). Every part is nullable: the reader fills what it finds and
    // RecipeOf decides whether that is a recipe.
    // Commits (Deskbar-reports #144) is left out of the file when empty (TolerantRecipeConverter writes it), so a recipe
    // without one is stored as before.
    sealed record DeployRecipeDto(IReadOnlyList<string>? Urls, string? Repository, DateTimeOffset? SetAt, string? State,
        DateTimeOffset? At, string? Note, IReadOnlyList<string>? Commits = null);

    // TaskItem.Cost as stored: one part per session. Read through TolerantCostConverter.
    sealed record CostDto(IReadOnlyList<SessionCostDto?>? Sessions);

    // One session's part: its totals and its split by model and by day.
    sealed record SessionCostDto(string? Session, long Input, long Written, long Read, long Output, decimal Dollars, int Calls,
        long LargestContext, DateTimeOffset Through, IReadOnlyList<ModelCostDto?>? Models, IReadOnlyList<DayCostDto?>? Days);

    sealed record ModelCostDto(string Model, long Tokens, decimal Dollars);

    sealed record DayCostDto(DateOnly Day, long Tokens, decimal Dollars);

    // TaskItem.Repeat as stored: the schedule's canonical text (RepeatSchedule.Text), the model and the folder. Every part
    // is nullable because the reader fills what it finds and FromDto decides whether that is a repeat.
    sealed record RepeatDto(string? Schedule, string? Model, string? Folder);

    // One reported deploy (TaskItem.Deployed): the pull request's key (PullRequestLink.Key), when, and the evidence.
    sealed record DeployedDto(string Key, DateTimeOffset At, string Note);

    // One status change (TaskItem.StatusLog). Both statuses go through the tolerant converter, like the task's own.
    // By, Session and Why (Deskbar task 7cbffc3d, StatusChange): who moved it, the Claude session when it was one, and why.
    // Left out while unknown, so an entry nobody named stays as short as before; read tolerantly, so a wrong-typed value
    // reads as unknown rather than failing the file, and an unknown name for By reads as nobody (StatusActorOf). Still
    // version 2: an older build ignores the three and drops them on its next save, which costs the attribution, never a task.
    sealed record StatusChangeDto(DateTimeOffset At, TaskStatus From, TaskStatus To,
        [property: JsonConverter(typeof(TolerantStringConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? By = null,
        [property: JsonConverter(typeof(TolerantStringConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Session = null,
        [property: JsonConverter(typeof(TolerantStringConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Why = null);

    // A StatusActor as stored: its name in lower case ("you", "claude", "manager", "command", "deskbar").
    static string? NameOf(Maybe<StatusActor> by) => by.Map(b => b.ToString().ToLowerInvariant()).GetValueOrDefault();

    // Read back by that name, ignoring case; anything else (a hand edit, a later build's new actor) reads as nobody named.
    static Maybe<StatusActor> StatusActorOf(string? name) =>
        Enum.GetValues<StatusActor>().Where(by => string.Equals(by.ToString(), name, StringComparison.OrdinalIgnoreCase))
            .Select(Maybe<StatusActor>.From).FirstOrDefault(Maybe<StatusActor>.None);

    static StatusChangeDto DtoOf(StatusChange c) =>
        new(c.At.ToUniversalTime(), c.From, c.To, NameOf(c.By), c.Session.GetValueOrDefault(), c.Why.GetValueOrDefault());

    static StatusChange ChangeOf(StatusChangeDto c) => new(c.At.ToUniversalTime(), c.From, c.To)
    {
        By = StatusActorOf(c.By),
        Session = string.IsNullOrWhiteSpace(c.Session) ? Maybe<string>.None : c.Session,
        Why = string.IsNullOrWhiteSpace(c.Why) ? Maybe<string>.None : c.Why,
    };

    // The assignee (Ruling 57): kind by name ("me", "claude", "colleague"), plus the id and name a colleague needs.
    sealed record AssigneeDto(string? Kind, string? Id, string? Name);

    sealed record FileDto(int Version, IReadOnlyList<TaskDto>? Tasks);

    // --- version 1, read only to migrate: just the fields the migration keeps (timer and history are ignored) ---

    sealed record Version1TaskDto(Guid Id, string? Title, Guid? WorkspaceId, DateTimeOffset Created, DateTimeOffset UpdatedAt, DateTimeOffset? DoneAt);

    sealed record Version1FileDto(IReadOnlyList<Version1TaskDto>? Tasks);

    // Only `version` is read first, to choose which shape to parse the rest as; no version means 1.
    sealed record VersionProbe(int? Version);

    sealed record Parsed(TaskBoard Board, bool WasVersion1);

    string TasksPath => Path.Combine(baseDirectory, "tasks.json");

    string Version1Path => TasksPath + ".v1";

    // The bytes of the version 1 file the last Load migrated, until the next Save keeps them as tasks.json.v1. The
    // store's one piece of state: it carries "what was loaded" from Load to Save, which the two-member seam has no
    // other way to say.
    Maybe<byte[]> version1Original = Maybe<byte[]>.None;

    // A missing file is the normal first run. An unreadable one falls back to the previous copy
    // (DurableFile.Read); only when both are unreadable is it a failure, and then the unreadable files are moved
    // aside (see the header) and the failure says where they went, which App traces.
    public Result<TaskBoard> Load() =>
        DurableFile.Read(TasksPath, Parse, new Parsed(TaskBoard.Empty, false))
            .MapError(error => $"{error}; {DurableFile.KeepAside(TasksPath)}")
            .Tap(parsed => version1Original = parsed.WasVersion1 ? Version1Source() : Maybe<byte[]>.None)
            .Map(parsed => parsed.Board);

    public Result Save(TaskBoard board) =>
        Result.Try(() =>
        {
            Directory.CreateDirectory(baseDirectory);
            KeepVersion1();
            // Flushed and swapped in with the old file kept as tasks.json.previous, as state.json is.
            (write ?? DurableFile.Write)(TasksPath, JsonSerializer.Serialize(new FileDto(CurrentVersion, board.Tasks.Select(ToDto).ToArray()), Options));
        }, e => $"Could not write {TasksPath}: {e.Message}");

    static Parsed Parse(string text) =>
        (JsonSerializer.Deserialize<VersionProbe>(text, Options) ?? throw new JsonException("tasks.json deserialized to null")).Version is null or 1
            ? new Parsed(new TaskBoard((JsonSerializer.Deserialize<Version1FileDto>(text, Options)?.Tasks ?? []).Select(FromVersion1).ToArray()), true)
            : new Parsed(Loaded((JsonSerializer.Deserialize<FileDto>(text, Options)?.Tasks ?? []).Select(FromDto)), false);

    // The board as loaded, from tasks.json here or from tasks.db's rows (SqliteTaskStore): one place for what a load does
    // beyond reading, so the two stores cannot drift apart.
    internal static TaskBoard Loaded(IEnumerable<TaskItem> tasks) =>
        new TaskBoard(tasks
                // Set-aside lines whose question is long gone fold on load too (task aa42794f), not only at the next change.
                .Select(t => t.WithSetAsideNotesFolded()).ToArray())
            // A session that left a task for another before TaskSession.MovedAt existed is marked so on load too
            // (Deskbar task 7aeaa377), or the old task would keep picking it until it next moves.
            .WithMovesMarked()
            // A thread that is another task's briefing issue is the user's own, not a colleague's (Deskbar task 67e79615),
            // marked on load too so a thread stored before TaskIssue.OwnTask existed reads right.
            .WithOwnTaskThreadsMarked();

    // ONE TASK AS A ROW (Deskbar task 3575eca8, tasks.db). SqliteTaskStore keeps each task as one row holding exactly the
    // TaskDto this file keeps in its array, so every tolerant reader and every "left out while none" above serves the
    // database as well, and a field added here later needs no change to the database's schema. Not indented: nobody
    // reads a row by eye, and the indentation was a third of the file.
    static readonly JsonSerializerOptions RowOptions = new(Options) { WriteIndented = false };

    internal static string RowOf(TaskItem task) => JsonSerializer.Serialize(ToDto(task), RowOptions);

    internal static TaskItem TaskOfRow(string json) =>
        FromDto(JsonSerializer.Deserialize<TaskDto>(json, RowOptions) ?? throw new JsonException("a task row deserialized to null"));

    // Which file the migrated board came from. DurableFile.Read parses tasks.json when it can; when it cannot, it
    // moves tasks.json aside and parses tasks.json.previous. So a tasks.json still in place is the one that was read.
    // A read that fails here (the file was locked a moment after parsing) only costs the .v1 copy: the board is
    // loaded, and the first save still rotates the version 1 file into tasks.json.previous.
    Maybe<byte[]> Version1Source() =>
        Result.Try(() => File.ReadAllBytes(File.Exists(TasksPath) ? TasksPath : DurableFile.PreviousOf(TasksPath)))
            .Match(bytes => Maybe.From(bytes), _ => Maybe<byte[]>.None);

    // Writes tasks.json.v1 once, before the first version 2 save replaces the version 1 file. Never over an existing
    // copy: that one is the first migration's, and a later version 1 file (restored by hand) must not replace it.
    //
    // BEST EFFORT. The copy is a courtesy to the timer build's file, and the save it runs inside is Petre's change to
    // his tasks: a copy that cannot be written (a lock, a full disk, a folder in the way) is traced and must never
    // fail that save. The bytes stay in memory, so the next save tries the copy again.
    void KeepVersion1()
    {
        if (version1Original.HasNoValue) return;
        var original = version1Original.Value;
        Result.Try(() =>
            {
                if (!File.Exists(Version1Path)) File.WriteAllBytes(Version1Path, original);
            }, e => $"could not keep the version 1 file as {Version1Path}: {e.Message}")
            .Tap(() => version1Original = Maybe<byte[]>.None)
            .TapError(error => trace?.Invoke($"tasks: {error}"));
    }

    static TaskDto ToDto(TaskItem t) =>
        new(t.Id, t.Title,
            t.WorkspaceId.HasValue ? t.WorkspaceId.Value : null,
            t.Status, t.StatusLine,
            t.Question.HasValue ? t.Question.Value : null,
            t.Created.ToUniversalTime(), t.UpdatedAt.ToUniversalTime(), t.Raised.ToUniversalTime(),
            t.Sessions.Select(s => new SessionDto(s.Id, s.Folder, s.Joined.ToUniversalTime(),
                s.Ended.HasValue ? s.Ended.Value.ToUniversalTime() : null,
                s.ReplacedAt.HasValue ? s.ReplacedAt.Value.ToUniversalTime() : null,
                s.FirstJoined.HasValue ? s.FirstJoined.Value.ToUniversalTime() : null,
                s.StoppedTurn.HasValue ? s.StoppedTurn.Value : null,
                s.EndedByUserAt.HasValue ? s.EndedByUserAt.Value.ToUniversalTime() : null,
                s.MovedAt.HasValue ? s.MovedAt.Value.ToUniversalTime() : null,
                s.Host.HasValue ? s.Host.Value : null)).ToArray(),
            t.Comments.Select(c => new CommentDto(c.Id, c.SessionId.HasValue ? c.SessionId.Value : null,
                c.At.ToUniversalTime(), c.Markdown, c.Settled.HasValue ? c.Settled.Value.ToUniversalTime() : null, c.Asks ? true : null, c.FromClaude ? true : null,
                c.OffersMove.HasValue ? c.OffersMove.Value : null,
                c.MovedHere ? true : null,
                c.Delivery.HasValue ? c.Delivery.Value.Mark.ToString().ToLowerInvariant() : null,
                c.Delivery.HasValue ? c.Delivery.Value.At.ToUniversalTime() : null)).ToArray(),
            t.Important, t.Urgent, t.Rank,
            t.GoalId.HasValue ? t.GoalId.Value : null,
            new AssigneeDto(t.Assignee.Kind.ToString().ToLowerInvariant(), t.Assignee.Id, t.Assignee.Name),
            t.Description.Length > 0 ? t.Description : null,
            t.WaitingSince.HasValue ? t.WaitingSince.Value.ToUniversalTime() : null,
            t.Adopted,
            t.HandedBack.HasValue ? t.HandedBack.Value.ToUniversalTime() : null,
            t.QuestionSetAside.HasValue ? t.QuestionSetAside.Value : null,
            t.ParentId.HasValue ? t.ParentId.Value : null,
            t.SnoozedUntil.HasValue ? t.SnoozedUntil.Value.ToUniversalTime() : null,
            t.Pin,
            t.StatusLog.Count > 0 ? t.StatusLog.Select(DtoOf).ToArray() : null,
            t.PullRequests.Count > 0 ? t.PullRequests.Select(p => p.Url).ToArray() : null,
            t.DuplicateOf.HasValue ? t.DuplicateOf.Value : null,
            t.Related.Count > 0 ? t.Related : null,
            t.Deployed.Count > 0 ? t.Deployed.Select(d => new DeployedDto(d.Key, d.At.ToUniversalTime(), d.Note)).ToArray() : null,
            // The schedule is stored as its canonical text, which TaskRepeats.Parse reads back to the same schedule.
            t.Repeat.HasValue ? new RepeatDto(t.Repeat.Value.Schedule.Text, t.Repeat.Value.Model, t.Repeat.Value.Folder) : null,
            t.NextRun.HasValue ? t.NextRun.Value.ToUniversalTime() : null,
            t.RunDoneAt.HasValue ? t.RunDoneAt.Value.ToUniversalTime() : null,
            t.QuestionOptions.Count > 0 ? t.QuestionOptions : null,
            t.DeployPullRequests.Count > 0 ? t.DeployPullRequests.Select(p => p.Url).ToArray() : null,
            t.DeployPullRequestsEnded.Count > 0 ? t.DeployPullRequestsEnded : null,
            t.QuestionIsDeploy ? true : null,
            t.DeployUnknown.HasValue ? t.DeployUnknown.Value.Reason : null,
            t.DeployUnknown.HasValue ? t.DeployUnknown.Value.At.ToUniversalTime() : null,
            t.Cost.HasValue ? CostDtoOf(t.Cost.Value) : null,
            t.PinnedOnTop ? true : null,
            t.DeployRecipe.HasValue ? RecipeDtoOf(t.DeployRecipe.Value) : null,
            t.HandBackAsked ? true : null,
            t.AnsweredInReply.HasValue ? t.AnsweredInReply.Value.ToUniversalTime() : null,
            t.FirstWords.Length > 0 ? t.FirstWords : null,
            t.Issues.Count > 0
                ? t.Issues.Select(i => new IssueDto(i.Link.Url, i.Side switch { IssueSide.Picked => "picked", IssueSide.Author => "author", IssueSide.Asked => "asked", IssueSide.Briefing => "briefing", _ => "filed" }, i.LastComment, i.Closed ? true : null, i.Since, i.Clicked ? true : null, i.Reviews ? true : null, i.LastReview, i.Announced ? true : null, i.LastLineAt, i.LastLineComment, i.FinishTold ? true : null, i.Withdrawn ? true : null, i.Draft, i.Head, i.Requested, i.OwnTask ? true : null, i.HeardClosed ? true : null)).ToArray()
                : null,
            t.WaitsForSubtasks ? true : null,
            t.HandedOver.Count > 0
                ? t.HandedOver.Select(s => new SessionDto(s.Id, s.Folder, s.Joined.ToUniversalTime(), s.Ended.HasValue ? s.Ended.Value.ToUniversalTime() : null)).ToArray()
                : null,
            t.Batch ? true : null,
            t.MoveOffered ? true : null,
            t.FixedBy.HasValue ? t.FixedBy.Value : null,
            t.FiledBySession ? true : null,
            t.Priority ? true : null,
            t.CloseWhenFinished ? true : null,
            t.ReopenedByReply.HasValue ? t.ReopenedByReply.Value.ToUniversalTime() : null,
            t.DeployNoticed.Count > 0 ? t.DeployNoticed : null,
            t.Brief.HasValue ? new BriefDto(t.Brief.Value.Text, t.Brief.Value.At.ToUniversalTime()) : null,
            t.BriefingSync.TryGetValue(out var sync)
                ? new BriefingSyncDto(sync.Hash, sync.Title, sync.Finished, sync.At.ToUniversalTime())
                : null,
            t.SortingOut ? true : null,
            t.Unclaimed ? true : null,
            t.StartOn.GetValueOrDefault(),
            t.StartedBy.HasValue ? t.StartedBy.Value : null,
            t.People.Count > 0 ? t.People.Select(p => p.Stored).ToArray() : null,
            t.Evergreen ? true : null,
            t.SleepsWithProject.HasValue ? t.SleepsWithProject.Value : null,
            t.Opened.HasValue ? t.Opened.Value.ToUniversalTime() : null,
            t.OwnWorkspace.HasValue ? t.OwnWorkspace.Value : null,
            t.OwnWorkspaceOfferHidden ? true : null,
            t.FormerIds.Count > 0 ? t.FormerIds : null,
            t.SealId.HasValue ? t.SealId.Value : null,
            t.SessionLine.HasValue ? new SessionLineDto(t.SessionLine.Value.Text, t.SessionLine.Value.Carried ? true : null) : null);

    // A recipe as stored: its state by name, with the time and note of a match or a drop.
    static DeployRecipeDto RecipeDtoOf(DeployRecipe r) =>
        (r.State switch
        {
            DeployRecipeState.Matched m => new DeployRecipeDto(r.Urls, r.Repository, r.SetAt.ToUniversalTime(), "matched", m.At.ToUniversalTime(), m.Evidence),
            DeployRecipeState.Dropped d => new DeployRecipeDto(r.Urls, r.Repository, r.SetAt.ToUniversalTime(), "dropped", d.At.ToUniversalTime(), d.Reason),
            _ => new DeployRecipeDto(r.Urls, r.Repository, r.SetAt.ToUniversalTime(), "live", null, null),
        }) with { Commits = r.Commits.Count > 0 ? r.Commits : null };

    // A stored recipe as a DeployRecipe, or none (Deskbar task 30a1e404). It needs at least one URL, a repository and a
    // hand-over time; a matched or dropped one needs its time and note too. A state this build does not know (a newer
    // build's) reads as none rather than as live, so this build never checks, or claims, what it cannot read.
    static Maybe<DeployRecipe> RecipeOf(DeployRecipeDto? stored) =>
        stored is { Urls: { Count: > 0 } urls, Repository: { } repository, SetAt: { } setAt } && !string.IsNullOrWhiteSpace(repository)
            ? (stored.State?.ToLowerInvariant() switch
            {
                null or "live" => Maybe<DeployRecipeState>.From(new DeployRecipeState.Live()),
                "matched" when stored is { At: { } at, Note: { } note } => new DeployRecipeState.Matched(at.ToUniversalTime(), note),
                "dropped" when stored is { At: { } at, Note: { } note } => new DeployRecipeState.Dropped(at.ToUniversalTime(), note),
                _ => Maybe<DeployRecipeState>.None,
            }).Map(state => new DeployRecipe(urls.ToArray(), repository.Trim().ToLowerInvariant(), setAt.ToUniversalTime(), state)
            {
                // The pinned commits (Deskbar-reports #144): only well-formed ones, lower case, as Words takes them.
                Commits = (stored.Commits ?? []).Where(c => c is not null && DeployRecipes.IsCommit(c)).Select(c => c.ToLowerInvariant()).Distinct().ToArray(),
            })
            : Maybe<DeployRecipe>.None;

    static CostDto CostDtoOf(TaskCost c) =>
        new(c.Sessions.Select(s => new SessionCostDto(s.Session, s.Input, s.Written, s.Read, s.Output, s.Dollars, s.Calls,
                s.LargestContext, s.Through.ToUniversalTime(),
                s.Models.Select(m => new ModelCostDto(m.Model, m.Tokens, m.Dollars)).ToArray(),
                s.Days.Select(d => new DayCostDto(d.Day, d.Tokens, d.Dollars)).ToArray()))
            .ToArray());

    // A stored cost as a TaskCost, or none when no part of it reads (a hand edit, or a damaged entry). A part without a
    // session id or a call is dropped, missing lists read as empty, and model entries without a name are dropped.
    static Maybe<TaskCost> CostOf(CostDto? stored) =>
        (stored?.Sessions ?? []).OfType<SessionCostDto>().Where(s => !string.IsNullOrWhiteSpace(s.Session) && s.Calls > 0)
            .Select(s => new SessionCost(s.Session!, s.Input, s.Written, s.Read, s.Output, s.Dollars, s.Calls, s.LargestContext,
                s.Through.ToUniversalTime(),
                (s.Models ?? []).OfType<ModelCostDto>().Where(m => !string.IsNullOrWhiteSpace(m.Model)).Select(m => new ModelCost(m.Model, m.Tokens, m.Dollars)).ToArray(),
                (s.Days ?? []).OfType<DayCostDto>().Select(d => new DayCost(d.Day, d.Tokens, d.Dollars)).ToArray()))
            .ToArray() is { Length: > 0 } parts
            ? new TaskCost(parts)
            : Maybe<TaskCost>.None;

    static TaskItem FromDto(TaskDto d) =>
        new(d.Id, d.Title ?? "",
            d.WorkspaceId is { } w ? w : Maybe<Guid>.None,
            d.Status, d.StatusLine ?? "", Maybe.From(d.Question),
            d.Created.ToUniversalTime(), d.UpdatedAt.ToUniversalTime(), (d.Raised ?? d.Created).ToUniversalTime(),
            (d.Sessions ?? []).Select(s => new TaskSession(s.Id ?? "", s.Folder ?? "", s.Joined.ToUniversalTime(),
                s.Ended is { } ended ? ended.ToUniversalTime() : Maybe<DateTimeOffset>.None)
            {
                ReplacedAt = s.ReplacedAt is { } replaced ? replaced.ToUniversalTime() : Maybe<DateTimeOffset>.None,
                FirstJoined = s.FirstJoined is { } first ? first.ToUniversalTime() : Maybe<DateTimeOffset>.None,
                StoppedTurn = string.IsNullOrWhiteSpace(s.StoppedTurn) ? Maybe<string>.None : s.StoppedTurn,
                EndedByUserAt = s.EndedByUser is { } byUser ? byUser.ToUniversalTime() : Maybe<DateTimeOffset>.None,
                MovedAt = s.MovedAt is { } moved ? moved.ToUniversalTime() : Maybe<DateTimeOffset>.None,
                Host = s.Host is { } host ? host : Maybe<Guid>.None,
            }).ToArray(),
            (d.Comments ?? []).Select(c => new TaskComment(c.Id, Maybe.From(c.SessionId), c.At.ToUniversalTime(), c.Markdown ?? "")
            { Settled = c.Settled is { } settled ? settled.ToUniversalTime() : Maybe<DateTimeOffset>.None, Asks = c.Asks ?? false, FromClaude = c.FromClaude ?? false,
              OffersMove = c.OffersMove is { } offered ? offered : Maybe<Guid>.None,
              MovedHere = c.MovedHere ?? false,
              Delivery = DeliveryOf(c.Mark, c.MarkAt) }
            // Deskbar's own lines saved before they had an author of their own (TaskComment.DeskbarAuthor).
            .Attributed()).ToArray())
        {
            Important = d.Important ?? false,
            Urgent = d.Urgent ?? false,
            Description = d.Description ?? "",
            WaitingSince = d.WaitingSince is { } since ? since.ToUniversalTime() : Maybe<DateTimeOffset>.None,
            Rank = d.Rank ?? FallbackRank(d.Status, d.Raised ?? d.Created),
            GoalId = d.GoalId is { } goal ? goal : Maybe<Guid>.None,
            // A task saved before the field existed, or with one this build cannot read, gets it derived (Assignee.DerivedFor).
            Assignee = (d.Assignee is { } a ? Assignee.From(a.Kind, a.Id, a.Name) : Maybe<Assignee>.None)
                .GetValueOrDefault(Assignee.DerivedFor((d.Sessions ?? []).Count > 0, d.Status)),
            Adopted = d.Adopted ?? false,
            HandedBack = d.HandedBack is { } handed ? handed.ToUniversalTime() : Maybe<DateTimeOffset>.None,
            QuestionSetAside = string.IsNullOrWhiteSpace(d.QuestionSetAside) ? Maybe<string>.None : d.QuestionSetAside,
            ParentId = d.ParentId is { } parent ? parent : Maybe<Guid>.None,
            SnoozedUntil = d.SnoozedUntil is { } snoozed ? snoozed.ToUniversalTime() : Maybe<DateTimeOffset>.None,
            Pin = d.Pin ?? FallbackPin(d.Raised ?? d.Created),
            StatusLog = (d.StatusLog ?? []).Where(c => c is not null).Select(ChangeOf).ToArray(),
            // Each stored URL read back as a link; a hand-edited entry that is no pull request link is dropped, and two
            // spellings of one pull request are one.
            PullRequests = (d.PullRequests ?? []).SelectMany(AskedPullRequests.In).DistinctBy(p => p.Key).ToArray(),
            // The deploy pull requests read the same way (task 1565789d); their told keys are kept as written, lower case.
            DeployPullRequests = (d.DeployPullRequests ?? []).SelectMany(AskedPullRequests.In).DistinctBy(p => p.Key).ToArray(),
            DeployPullRequestsEnded = (d.DeployPullRequestsEnded ?? []).Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(k => k.ToLowerInvariant()).Distinct().ToArray(),
            DuplicateOf = d.DuplicateOf is { } original ? original : Maybe<Guid>.None,
            Related = (d.Related ?? []).Distinct().ToArray(),
            // Each pull request once, its first report kept (MarkDeployed never records one twice; a hand edit might).
            Deployed = (d.Deployed ?? []).Select(p => new DeployedPullRequest(p.Key, p.At.ToUniversalTime(), p.Note))
                .DistinctBy(p => p.Key).ToArray(),
            Repeat = RepeatOf(d.Repeat),
            NextRun = d.NextRun is { } due ? due.ToUniversalTime() : Maybe<DateTimeOffset>.None,
            RunDoneAt = d.RunDoneAt is { } runDone ? runDone.ToUniversalTime() : Maybe<DateTimeOffset>.None,
            // The options only mean something beside a question, and only when they obey the limits (AnswerOptions.Check): a
            // hand-edited list that does not reads as none, as a list with no question does, rather than as buttons the
            // rules would never have let an ask store.
            QuestionOptions = !string.IsNullOrWhiteSpace(d.Question) && AnswerOptions.Check(d.QuestionOptions) is { IsSuccess: true } options
                ? options.Value
                : [],
            // The hand-over mark lives with its question, open or set aside (TaskBoard.HandOverKept); alone it means nothing.
            QuestionIsDeploy = d.QuestionIsDeploy == true && (!string.IsNullOrWhiteSpace(d.Question) || !string.IsNullOrWhiteSpace(d.QuestionSetAside)),
            // The reason is the record (task 485ba96b); its time falls back to the task's last change when a hand edit lost it.
            DeployUnknown = string.IsNullOrWhiteSpace(d.DeployUnknown)
                ? Maybe<DeployUnknownReport>.None
                : new DeployUnknownReport((d.DeployUnknownAt ?? d.UpdatedAt).ToUniversalTime(), d.DeployUnknown.Trim()),
            Cost = CostOf(d.Cost),
            // Pinned to the top of the Inbox (task be98c892); absent, or anything but true, reads as not pinned.
            PinnedOnTop = d.PinnedOnTop == true,
            // Only beside a hand-back: the mark says how that hand-back came about, and means nothing without one.
            HandBackAsked = d.HandBackAsked == true && d.HandedBack is not null,
            DeployRecipe = RecipeOf(d.DeployRecipe),
            AnsweredInReply = d.AnsweredInReply is { } answered ? answered.ToUniversalTime() : Maybe<DateTimeOffset>.None,
            FirstWords = d.FirstWords ?? "",
            // Each stored thread (an issue, or since the PR comment watch a pull request) read back with its side and memory;
            // one whose url is neither is dropped, and two spellings of one thread are one (TaskIssues.Thread). A side that
            // is not one of the four strings reads as "filed", as it always did.
            Issues = (d.Issues ?? [])
                .SelectMany(i => TaskIssues.Thread(i.Url).Take(1).Select(link => new TaskIssue(link,
                    i.Side switch { "picked" => IssueSide.Picked, "author" => IssueSide.Author, "asked" => IssueSide.Asked, "briefing" => IssueSide.Briefing, _ => IssueSide.Filed },
                    i.LastComment, i.Closed == true, i.Since, i.Clicked == true, i.Reviews == true, i.LastReview, i.Announced == true, i.LastLineAt, i.LastLineComment, i.FinishTold == true, i.Withdrawn == true, i.Draft,
                    string.IsNullOrWhiteSpace(i.Head) ? null : i.Head, i.Requested, i.OwnTask == true, i.HeardClosed == true)))
                .DistinctBy(i => i.Link.Key)
                .ToArray(),
            // Deskbar task a23a93e4: absent, or anything but true, reads as not waiting.
            WaitsForSubtasks = d.WaitsForSubtasks == true,
            // Deskbar task dc117467: an entry without an id names no session and is dropped.
            HandedOver = (d.HandedOver ?? []).Where(s => !string.IsNullOrWhiteSpace(s.Id))
                .Select(s => new TaskSession(s.Id!, s.Folder ?? "", s.Joined.ToUniversalTime(),
                    s.Ended is { } ended ? ended.ToUniversalTime() : Maybe<DateTimeOffset>.None))
                .DistinctBy(s => s.Id).ToArray(),
            // Deskbar task efab8102: absent, or anything but true, reads as no batch.
            Batch = d.Batch == true,
            // Deskbar task bfa53bb3: absent, or anything but true, reads as never offered.
            MoveOffered = d.MoveOffered == true,
            // Deskbar task 29187cc1: absent means fixed by nothing. A link naming a task no longer on the board reads as
            // none (TaskBoard.FixedByTarget), as a stale duplicateOf does.
            FixedBy = d.FixedBy is { } fixer ? fixer : Maybe<Guid>.None,
            // Deskbar task 21476d41: absent, or anything but true, reads as a task Petre added.
            FiledBySession = d.FiledBySession == true,
            // Deskbar task 861bbb5a: absent, or anything but true, reads as an ordinary task that waits its turn.
            Priority = d.Priority == true,
            // Deskbar task 8e5b3ab2: absent, or anything but true, reads as a task that can be done.
            Evergreen = d.Evergreen == true,
            // Deskbar task c6dc34b6: absent reads as a task that sleeps (if at all) on its own. Only meaningful while the
            // task is snoozed, so a flag left on an awake task by a hand-edited file is dropped here.
            SleepsWithProject = d.SleepsWithProject is { } project && d.SnoozedUntil is not null ? project : Maybe<Guid>.None,
            // Deskbar task acca670c: absent, or unreadable, reads as a task he never opened.
            Opened = d.Opened is { } opened ? opened.ToUniversalTime() : Maybe<DateTimeOffset>.None,
            // Deskbar task 4283d685: absent, or anything but true, reads as a task that stays in view.
            CloseWhenFinished = d.CloseWhenFinished == true,
            // Deskbar task 683b662c: absent reads as a task with no own workspace, and a missing flag as an offer not hidden.
            OwnWorkspace = d.OwnWorkspace is { } own ? own : Maybe<Guid>.None,
            OwnWorkspaceOfferHidden = d.OwnWorkspaceOfferHidden == true,
            FormerIds = (d.FormerIds ?? []).Distinct().ToArray(),
            SealId = d.SealId is { } seal ? seal : Maybe<Guid>.None,
            // Deskbar-reports #203: absent, or with no text, reads as a task no session wrote a line on.
            SessionLine = d.SessionLine is { Text: { } wrote } && !string.IsNullOrWhiteSpace(wrote)
                ? new SessionLine(wrote, d.SessionLine.Carried == true)
                : Maybe<SessionLine>.None,
            // Deskbar task f1168835: absent, or unreadable, reads as a task no message of his reopened.
            ReopenedByReply = d.ReopenedByReply is { } reopened ? reopened.ToUniversalTime() : Maybe<DateTimeOffset>.None,
            // The told keys kept as written, lower case, like DeployPullRequestsEnded (Deskbar task c5629563).
            DeployNoticed = (d.DeployNoticed ?? []).Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.ToLowerInvariant()).Distinct().ToArray(),
            // Task-issue design spec: a brief with no text reads as none.
            Brief = d.Brief is { Text: { } briefText, At: var briefAt } && !string.IsNullOrWhiteSpace(briefText)
                ? new TaskBrief(briefText, briefAt.ToUniversalTime())
                : Maybe<TaskBrief>.None,
            // Task-issue design spec: a stored sync record reads back whole, even with a blank hash. The writer stores one
            // when only the issue's state was written so far (a close before any edit, TaskIssueWriter.Wrote from
            // Unwritten), and reading it as none would forget Finished and send the close again after every restart
            // (final review, minors). A blank hash still differs from any rendered one, so the body is written once more.
            BriefingSync = d.BriefingSync is { Hash: var syncHash, Title: var syncTitle, Finished: var syncFinished, At: var syncAt }
                ? new BriefingSync(syncHash ?? "", syncTitle ?? "", syncFinished == true, syncAt.ToUniversalTime())
                : Maybe<BriefingSync>.None,
            SortingOut = d.SortingOut == true,
            // Task-issue button spec: absent, or anything but true, reads as a thread Start has nothing to claim on.
            Unclaimed = d.Unclaimed == true,
            // Server-first placement PR 3: a blank word reads as none, the repo's setting then places the task.
            StartOn = string.IsNullOrWhiteSpace(d.StartOn) ? Maybe<string>.None : d.StartOn.Trim(),
            // Deskbar task 2cac9192: absent or blank reads as an ordinary task, no helper.
            StartedBy = string.IsNullOrWhiteSpace(d.StartedBy) ? Maybe<string>.None : d.StartedBy,
            // Deskbar task 6808d744: a damaged entry is dropped, a login twice is kept once (TaskPeople.With).
            People = TaskPeople.With([], (d.People ?? []).Select(TaskPerson.FromStored).Where(p => p.HasValue).Select(p => p.Value)),
        };

    // A stored repeat as a TaskRepeat, or none (task 0b78269e). It needs a schedule that parses (so a minute-level hand edit
    // under the 15 minute floor is refused here too), a model ClaudeStart.Model accepts (it ends up on a command line)
    // and a folder that is not blank. The model is stored trimmed by ClaudeStart.Model, so a padded one reads cleanly.
    static Maybe<TaskRepeat> RepeatOf(RepeatDto? stored) =>
        stored is { Schedule: { } schedule, Model: { } model, Folder: { } folder }
        && !string.IsNullOrWhiteSpace(folder)
        && TaskRepeats.Parse(schedule) is { IsSuccess: true } parsed
        && ClaudeStart.Model(model) is { IsSuccess: true } accepted
            ? new TaskRepeat(parsed.Value, accepted.Value, folder)
            : Maybe<TaskRepeat>.None;

    // A pin for a task saved before pins existed: the later raised, the higher (smaller is higher), so the pinned block
    // keeps the latest-first order it had and the first save writes it down. A task joining the block goes one above the
    // smallest pin of its part (TaskBoard.TopPin), so it lands on top of these too.
    static double FallbackPin(DateTimeOffset raised) => -raised.ToUnixTimeMilliseconds();

    // The rank a task saved before ranks existed gets, so the tasks keep the order the bar showed them in then:
    // Waiting on you first, then Done, then the rest, each group the latest raised first. Smaller is higher, so the
    // later raised is the more negative, and each earlier group sits a band of 10^13 further up (milliseconds since
    // 1970 are under 2 * 10^12 until the year 2033, and doubles hold these whole numbers exactly). Waiting on you is
    // pinned above the quadrants anyway; its band only decides where such a task lands once it is answered.
    // Every task here has no flags, so all of them are in quadrant IV and this one band order is the whole order.
    static double FallbackRank(TaskStatus status, DateTimeOffset raised) =>
        -raised.ToUnixTimeMilliseconds()
        - status switch
        {
            TaskStatus.WaitingOnYou => 2e13,
            TaskStatus.Done => 1e13,
            _ => 0,
        };

    // The migration (see the header): live becomes a Backlog note, done becomes Closed, nothing else survives.
    static TaskItem FromVersion1(Version1TaskDto d) =>
        new(d.Id, d.Title ?? "",
            d.WorkspaceId is { } w ? w : Maybe<Guid>.None,
            d.DoneAt.HasValue ? TaskStatus.Closed : TaskStatus.Backlog, "", Maybe<string>.None,
            d.Created.ToUniversalTime(), d.UpdatedAt.ToUniversalTime(), d.Created.ToUniversalTime(),
            Array.Empty<TaskSession>(), Array.Empty<TaskComment>());

    // TOLERANT READS of the optional fields added after version 2 shipped (review of the assignee batch): a value of the
    // wrong type (`"assignee":"me"`, `{"kind":5}`, `"description":5`, `"settled":"garbage"`), from a hand edit or a newer
    // build, reads as ABSENT (and the assignee is then derived), never as a failed parse: a failed parse makes the whole
    // file unreadable, which is the one thing this file must not do over a single field. Each skips what it cannot use.

    // An object whose `kind`, `id` and `name` are strings; anything else, an object with other types in them included,
    // reads as absent for the field that is wrong (Assignee.From then reads a missing kind as none).
    sealed class TolerantAssigneeConverter : JsonConverter<AssigneeDto?>
    {
        public override AssigneeDto? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                return null;
            }
            string? kind = null, id = null, name = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                var property = reader.GetString() ?? "";
                reader.Read();
                var text = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                reader.Skip();
                if (property.Equals("kind", StringComparison.OrdinalIgnoreCase)) kind = text;
                else if (property.Equals("id", StringComparison.OrdinalIgnoreCase)) id = text;
                else if (property.Equals("name", StringComparison.OrdinalIgnoreCase)) name = text;
            }
            return new AssigneeDto(kind, id, name);
        }

        public override void Write(Utf8JsonWriter writer, AssigneeDto? value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value is null ? null : new { kind = value.Kind, id = value.Id, name = value.Name }, options);
    }

    // A string, or absent for any other type.
    // A comment's mark as stored (CommentDto.Mark, MarkAt): one of the three words with its time, or none. Parsed by name,
    // never by number, so "2" in a hand-edited file is no mark rather than Read.
    static Maybe<CommentDelivery> DeliveryOf(string? mark, DateTimeOffset? at) =>
        mark is not null && at is { } when && !mark.Any(char.IsDigit) && Enum.TryParse<CommentMark>(mark, ignoreCase: true, out var parsed)
            && Enum.IsDefined(parsed)
            ? new CommentDelivery(parsed, when.ToUniversalTime())
            : Maybe<CommentDelivery>.None;

    sealed class TolerantStringConverter : JsonConverter<string?>
    {
        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String) return reader.GetString();
            reader.Skip();
            return null;
        }

        public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options) => writer.WriteStringValue(value);
    }

    // An array's string entries (task e7aa49b1, `pullRequests`); anything that is not an array reads as absent, and an
    // entry that is not a string is skipped, so one odd value never fails the whole file.
    sealed class TolerantStringListConverter : JsonConverter<IReadOnlyList<string>?>
    {
        public override IReadOnlyList<string>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartArray)
            {
                reader.Skip();
                return null;
            }
            var items = new List<string>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType == JsonTokenType.String) items.Add(reader.GetString()!);
                else reader.Skip();
            }
            return items;
        }

        public override void Write(Utf8JsonWriter writer, IReadOnlyList<string>? value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            (value ?? []).ToList().ForEach(writer.WriteStringValue);
            writer.WriteEndArray();
        }
    }

    // The `deployed` array (task 8470d176, phase 2, TaskItem.Deployed): anything that is not an array reads as absent,
    // and an entry that is not an object with a string key, a date-time string at and a string note is skipped, so one
    // hand-edited entry never fails the whole file. The key is kept lower case, as PullRequestLink.Key makes it.
    // The `issues` list (Deskbar task 4c1efc97): anything but an array reads as none, and an entry is kept only when it is
    // an object with a string `url`; its other parts read as missing when they have the wrong type (property names in any
    // case). One wrong-typed value never fails the whole file.
    sealed class TolerantIssueListConverter : JsonConverter<IReadOnlyList<IssueDto>?>
    {
        public override IReadOnlyList<IssueDto>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            return document.RootElement.ValueKind != JsonValueKind.Array
                ? null
                : document.RootElement.EnumerateArray().Select(Entry).Where(e => e is not null).Select(e => e!).ToArray();
        }

        static IssueDto? Entry(JsonElement entry) =>
            entry.ValueKind == JsonValueKind.Object && Part(entry, "url") is { ValueKind: JsonValueKind.String } url
                ? new IssueDto(url.GetString()!,
                    Part(entry, "side") is { ValueKind: JsonValueKind.String } side ? side.GetString()!.ToLowerInvariant() : "filed",
                    Part(entry, "lastComment") is { ValueKind: JsonValueKind.Number } last && last.TryGetInt64(out var n) ? n : null,
                    Part(entry, "closed") is { ValueKind: JsonValueKind.True } ? true : null,
                    Part(entry, "since") is { ValueKind: JsonValueKind.String } since && since.TryGetDateTimeOffset(out var at) ? at : null,
                    Part(entry, "clicked") is { ValueKind: JsonValueKind.True } ? true : null,
                    Part(entry, "reviews") is { ValueKind: JsonValueKind.True } ? true : null,
                    Part(entry, "lastReview") is { ValueKind: JsonValueKind.Number } lastReview && lastReview.TryGetInt64(out var r) ? r : null,
                    Part(entry, "announced") is { ValueKind: JsonValueKind.True } ? true : null,
                    Part(entry, "lastLineAt") is { ValueKind: JsonValueKind.String } lineAt && lineAt.TryGetDateTimeOffset(out var la) ? la : null,
                    Part(entry, "lastLineComment") is { ValueKind: JsonValueKind.Number } lastLine && lastLine.TryGetInt64(out var l) ? l : null,
                    // FinishTold: TaskIssue.FinishTold (Deskbar task f1539add), written only when true.
                    Part(entry, "finishTold") is { ValueKind: JsonValueKind.True } ? true : null,
                    // Withdrawn: TaskIssue.Withdrawn (Deskbar-reports #138), written only when true.
                    Part(entry, "withdrawn") is { ValueKind: JsonValueKind.True } ? true : null,
                    // Draft: TaskIssue.Draft (Deskbar-reports #138), written when set.
                    Part(entry, "draft") switch { { ValueKind: JsonValueKind.True } => true, { ValueKind: JsonValueKind.False } => false, _ => (bool?)null },
                    // Head and Requested: TaskIssue.Head and TaskIssue.Requested (Deskbar-reports #143), written when set.
                    Part(entry, "head") is { ValueKind: JsonValueKind.String } head ? head.GetString() : null,
                    Part(entry, "requested") switch { { ValueKind: JsonValueKind.True } => true, { ValueKind: JsonValueKind.False } => false, _ => (bool?)null },
                    // OwnTask: TaskIssue.OwnTask (Deskbar task 67e79615), written only when true. Loaded marks it again anyway.
                    Part(entry, "ownTask") is { ValueKind: JsonValueKind.True } ? true : null,
                    // HeardClosed: TaskIssue.HeardClosed (Deskbar task b33b9d9f), written only when true.
                    Part(entry, "heardClosed") is { ValueKind: JsonValueKind.True } ? true : null)
                : null;

        static JsonElement? Part(JsonElement entry, string name) =>
            entry.EnumerateObject().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { Value.ValueKind: not JsonValueKind.Undefined } property
                ? property.Value
                : null;

        public override void Write(Utf8JsonWriter writer, IReadOnlyList<IssueDto>? value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            (value ?? []).ToList().ForEach(i =>
            {
                writer.WriteStartObject();
                writer.WriteString("url", i.Url);
                writer.WriteString("side", i.Side);
                if (i.LastComment is { } last) writer.WriteNumber("lastComment", last);
                if (i.Closed == true) writer.WriteBoolean("closed", true);
                if (i.Since is { } since) writer.WriteString("since", since);
                if (i.Clicked == true) writer.WriteBoolean("clicked", true);
                if (i.Reviews == true) writer.WriteBoolean("reviews", true);
                if (i.LastReview is { } lastReview) writer.WriteNumber("lastReview", lastReview);
                if (i.Announced == true) writer.WriteBoolean("announced", true);
                if (i.LastLineAt is { } lastLineAt) writer.WriteString("lastLineAt", lastLineAt);
                if (i.LastLineComment is { } lastLine) writer.WriteNumber("lastLineComment", lastLine);
                if (i.FinishTold == true) writer.WriteBoolean("finishTold", true);
                if (i.Withdrawn == true) writer.WriteBoolean("withdrawn", true);
                if (i.Draft is { } draft) writer.WriteBoolean("draft", draft);
                if (!string.IsNullOrWhiteSpace(i.Head)) writer.WriteString("head", i.Head);
                if (i.Requested is { } requested) writer.WriteBoolean("requested", requested);
                if (i.OwnTask == true) writer.WriteBoolean("ownTask", true);
                if (i.HeardClosed == true) writer.WriteBoolean("heardClosed", true);
                writer.WriteEndObject();
            });
            writer.WriteEndArray();
        }
    }

    sealed class TolerantDeployedListConverter : JsonConverter<IReadOnlyList<DeployedDto>?>
    {
        public override IReadOnlyList<DeployedDto>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            return document.RootElement.ValueKind != JsonValueKind.Array
                ? null
                : document.RootElement.EnumerateArray().Select(Entry).Where(e => e is not null).Select(e => e!).ToArray();
        }

        // One entry, or null when it lacks any of its three parts (property names in any case, as the Web defaults read).
        static DeployedDto? Entry(JsonElement entry) =>
            entry.ValueKind == JsonValueKind.Object
            && Text(entry, "key") is { Length: > 0 } key
            && Text(entry, "note") is { } note
            && Text(entry, "at") is { } at
            && DateTimeOffset.TryParse(at, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var when)
                ? new DeployedDto(key.ToLowerInvariant(), when, note)
                : null;

        // A string property's value by its name in any case, or null when it is missing or not a string.
        static string? Text(JsonElement entry, string name) =>
            entry.EnumerateObject().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is
                { Value.ValueKind: JsonValueKind.String } property
                ? property.Value.GetString()
                : null;

        public override void Write(Utf8JsonWriter writer, IReadOnlyList<DeployedDto>? value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            (value ?? []).ToList().ForEach(d =>
            {
                writer.WriteStartObject();
                writer.WriteString("key", d.Key);
                writer.WriteString("at", d.At);
                writer.WriteString("note", d.Note);
                writer.WriteEndObject();
            });
            writer.WriteEndArray();
        }
    }

    // The `repeat` object (task 0b78269e, TaskItem.Repeat): anything that is not an object reads as absent, and a part that
    // is not a string reads as missing (property names in any case, as the Web defaults read), so FromDto, which judges
    // the parts, sees null for it. One wrong-typed value never fails the whole file.
    // TaskItem.Cost as stored (task b0fd7957). Read with the plain web defaults inside a guard: a cost that does not read
    // (a hand edit, a number out of range, a missing field) reads as none and never fails the load of the whole file.
    sealed class TolerantCostConverter : JsonConverter<CostDto?>
    {
        static readonly JsonSerializerOptions Plain = new(JsonSerializerDefaults.Web);

        public override CostDto? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            try
            {
                return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Deserialize<CostDto>(Plain) : null;
            }
            catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException or NotSupportedException)
            {
                return null;
            }
        }

        public override void Write(Utf8JsonWriter writer, CostDto? value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value, Plain);
    }

    sealed class TolerantRepeatConverter : JsonConverter<RepeatDto?>
    {
        public override RepeatDto? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            return root.ValueKind != JsonValueKind.Object
                ? null
                : new RepeatDto(Text(root, "schedule"), Text(root, "model"), Text(root, "folder"));
        }

        // A string property's value by its name in any case, or null when it is missing or not a string.
        static string? Text(JsonElement entry, string name) =>
            entry.EnumerateObject().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is
                { Value.ValueKind: JsonValueKind.String } property
                ? property.Value.GetString()
                : null;

        public override void Write(Utf8JsonWriter writer, RepeatDto? value, JsonSerializerOptions options)
        {
            if (value is null)
            {
                writer.WriteNullValue();
                return;
            }
            writer.WriteStartObject();
            writer.WriteString("schedule", value.Schedule);
            writer.WriteString("model", value.Model);
            writer.WriteString("folder", value.Folder);
            writer.WriteEndObject();
        }
    }

    // The `deployRecipe` object (Deskbar task 30a1e404, TaskItem.DeployRecipe): anything that is not an object reads as
    // absent, and a part of the wrong type reads as missing (property names in any case), so RecipeOf, which judges the
    // parts, sees null for it. One wrong-typed value never fails the whole file.
    sealed class TolerantRecipeConverter : JsonConverter<DeployRecipeDto?>
    {
        public override DeployRecipeDto? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            return root.ValueKind != JsonValueKind.Object
                ? null
                : new DeployRecipeDto(Urls(root), Text(root, "repository"), Time(root, "setAt"), Text(root, "state"), Time(root, "at"), Text(root, "note"),
                    // The named commits (Deskbar-reports #144), read as the pages are; RecipeOf keeps the well-formed ones.
                    Strings(root, "commits"));
        }

        // The property by its name in any case, or none.
        static JsonElement? Property(JsonElement entry, string name) =>
            entry.EnumerateObject().Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(p => (JsonElement?)p.Value).FirstOrDefault();

        static string? Text(JsonElement entry, string name) =>
            Property(entry, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

        static DateTimeOffset? Time(JsonElement entry, string name) =>
            Property(entry, name) is { ValueKind: JsonValueKind.String } value && value.TryGetDateTimeOffset(out var time) ? time : null;

        // The string entries of the `urls` array; any other entry is skipped, and anything but an array reads as none.
        static IReadOnlyList<string>? Urls(JsonElement entry) => Strings(entry, "urls");

        // The string entries of the named array, as for `urls`.
        static IReadOnlyList<string>? Strings(JsonElement entry, string name) =>
            Property(entry, name) is { ValueKind: JsonValueKind.Array } array
                ? array.EnumerateArray().Where(u => u.ValueKind == JsonValueKind.String).Select(u => u.GetString()!).Where(u => u.Length > 0).ToArray()
                : null;

        public override void Write(Utf8JsonWriter writer, DeployRecipeDto? value, JsonSerializerOptions options)
        {
            if (value is null)
            {
                writer.WriteNullValue();
                return;
            }
            writer.WriteStartObject();
            writer.WriteStartArray("urls");
            (value.Urls ?? []).ToList().ForEach(writer.WriteStringValue);
            writer.WriteEndArray();
            writer.WriteString("repository", value.Repository);
            if (value.SetAt is { } setAt) writer.WriteString("setAt", setAt);
            writer.WriteString("state", value.State);
            if (value.At is { } at) writer.WriteString("at", at);
            if (value.Note is { } note) writer.WriteString("note", note);
            // Only when there are some (Deskbar-reports #144), so a recipe without one is written as before.
            if (value.Commits is { Count: > 0 } commits)
            {
                writer.WriteStartArray("commits");
                commits.ToList().ForEach(writer.WriteStringValue);
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
    }

    // A time written as a string that parses, or absent.
    sealed class TolerantTimeConverter : JsonConverter<DateTimeOffset?>
    {
        public override DateTimeOffset? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var parsed = reader.TokenType == JsonTokenType.String && reader.TryGetDateTimeOffset(out var time) ? time : (DateTimeOffset?)null;
            reader.Skip();
            return parsed;
        }

        public override void Write(Utf8JsonWriter writer, DateTimeOffset? value, JsonSerializerOptions options)
        {
            if (value is { } time) writer.WriteStringValue(time);
            else writer.WriteNullValue();
        }
    }

    // A GUID written as a string that parses, or absent (Deskbar task bfa53bb3, a comment's `offersMove`): anything else
    // reads as absent, so a hand edit cannot make the whole file unreadable over one comment.
    sealed class TolerantGuidConverter : JsonConverter<Guid?>
    {
        public override Guid? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var parsed = reader.TokenType == JsonTokenType.String && Guid.TryParse(reader.GetString(), out var id) ? id : (Guid?)null;
            reader.Skip();
            return parsed;
        }

        public override void Write(Utf8JsonWriter writer, Guid? value, JsonSerializerOptions options)
        {
            if (value is { } id) writer.WriteStringValue(id);
            else writer.WriteNullValue();
        }
    }

    // A flag written as true or false, or absent: anything else (a string, a number) reads as absent (task 968c2216,
    // a comment's `asks`), so a hand edit cannot make the whole file unreadable over one flag.
    sealed class TolerantFlagConverter : JsonConverter<bool?>
    {
        public override bool? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var parsed = reader.TokenType switch { JsonTokenType.True => true, JsonTokenType.False => false, _ => (bool?)null };
            reader.Skip();
            return parsed;
        }

        public override void Write(Utf8JsonWriter writer, bool? value, JsonSerializerOptions options)
        {
            if (value is { } flag) writer.WriteBooleanValue(flag);
            else writer.WriteNullValue();
        }
    }

    // Reads a TaskStatus from its name in any case and writes it as its name. Anything else, a name a newer build
    // added, a number or null included, reads as Backlog: an open task this build cannot place, which keeps it on
    // the list where Petre sees it. Failing instead would make the whole file unreadable over one word.
    sealed class TolerantStatusConverter : JsonConverter<TaskStatus>
    {
        public override TaskStatus Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var name = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
            // An object or array where the name should be: passed over whole, so the reader is left after it.
            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip();
            return Enum.GetValues<TaskStatus>()
                .Where(status => string.Equals(status.ToString(), name, StringComparison.OrdinalIgnoreCase))
                .DefaultIfEmpty(TaskStatus.Backlog)
                .First();
        }

        public override void Write(Utf8JsonWriter writer, TaskStatus value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString());
    }
}
