# Usage audit: where did the window go

[Deskbar task 1fa9d1fd](https://deskbar.app/task#1fa9d1fd-6d61-48ab-82f4-ed8efb108bc3). Asked for on 2026-11-29 ("create a
button which will audit this whole usage thing"); the shape (a table Deskbar computes, plus an optional explainer on a
cheap model) was picked on 2026-12-07, and button A below the same day.

As built (2026-12-08), where it differs from the text below: the explainer's model is a constant, Haiku
(`UsageAudits.ExplainerModel`), with no setting until one is asked for; it ends with a `task ask`, which is what lets
the keeper stop it, and it may add a backlog task or mark its own task done when the user picks that. The pipe answers
at once with the task and does not print the table (the table needs the transcripts read off the UI thread, a few
seconds); a session reads it with `task show`. `--explain` alone explains the last audit without a new table. The
click opens the task's page straight away, and the table arrives as Deskbar's line a few seconds later, with no
"reading transcripts" placeholder. The investigator keeps its digest and gets the audit as a second line under it.

## Why

On 11-29 the five-hour window jumped four times (64%, 61%, 77%, 91%), on 11-30 it ran from 85% to 97% under a hold, and on
12-01 it went from 76% to 95% in the evening. Each time a session was asked by hand to find out where it went, and each
did the same work: read every transcript in the window, weigh each call by the cache it wrote, find which road woke
each turn in the wake ledger, and name the culprits (cold reloads after a reset, the manager's wakes, compactions,
deploy checks, sessions that reloaded and found nothing to do). That is one click's work, not a conversation.

## What already exists

The usage investigator (docs/superpowers/specs/2026-11-29-usage-watch-design.md, section 4) writes a digest
(`UsageDigest`) as the first line of its task: calls by the road that woke them, the top sessions, cold reloads, empty
wakes, and what the reading has that the transcripts do not explain. The audit builds on it. What the digest lacks:

- It covers the 30 minutes before a trip, not a window.
- It weighs calls in dollars at API prices. The 11-29 fit (task 2da30d5d) found that the meter follows cache WRITES,
  about 9.7 points per million tokens, and that reads barely count. Dollars overweight a long session's reads.
- It has no view by task, no split of Deskbar's own spend from the user's, and nothing on keep-warm, compaction or the
  pace.

## What the audit answers

For a range (the current five-hour window by default, the previous one, or any two times):

1. **What used it**, in meter points, by cause and by task.
2. **Deskbar's own spend against the user's**: keeper resumes, reserve and machine-busy resumes, stall asks, deploy
   checks, watch nudges, queued starts, the manager, keep-warm pings, compactions before a resume, investigators; against
   the user's own comments, starts and typing.
3. **What was avoidable**: cold reloads keep-warm should have caught (the session was on keep-warm's list and still went
   cold), cold reloads compaction should have shrunk (a reload of a large context that was not compacted first), and
   wakes that found nothing to do.
4. **Whether the guards did their job**: keep-warm (pings, their cost, the reloads they saved and the ones they missed),
   compaction (how many, what they cost, what they saved on the reload that followed), and the pace and reserve (the
   point the reserve began, and what Deskbar's own wakes spent past it).

## The table

One markdown block, the same shape every time, so audits can be compared and the explainer reads it without guessing.
A sample with made-up numbers:

```
Usage audit 14:10 to 19:10 (this window, read 91% at 18:42).
Points are cache writes at 9.7 points per million (the 11-29 fit). Transcripts explain 88.4; the meter rose 91, so
2.6 came from elsewhere (another machine, claude.ai, or the fit's error).

| Who | Points | Share |
|---|--:|--:|
| Deskbar's own | 52.1 | 59% |
| Yours | 36.3 | 41% |

| Cause | Sessions | Calls | Points | Share |
|---|--:|--:|--:|--:|
| keeper-resume | 9 | 412 | 21.4 | 24% |
| user-comment | 6 | 380 | 19.0 | 21% |
| ...

| Task | Cause of most | Calls | Cold reloads | Compactions | Points |
|---|---|--:|--:|--:|--:|
| Manager | manager-wake | 140 | 3 | 1 | 9.8 |
| ...

Avoidable, 14.2 points:
- 6 cold reloads keep-warm should have caught, 7.9 points: 15:02 /iam-check-data (305K written, kept warm until 14:40) ...
- 3 reloads of a large context not compacted first, 4.1 points: ...
- 4 wakes that found nothing to do, 2.2 points: 16:20 stall-ask woke "Fix CI watch nudge", 5 calls ...

Keep-warm: 31 pings, 0.4 points; 11 sessions kept warm, 9 resumed warm, 2 went cold anyway (above).
Compaction: 12 before a resume, 2.1 points; they turned 2.4M of reload into 0.2M, about 21 points saved.
Pace: the reserve began at 85% at 17:58; Deskbar's own wakes spent 6.0 points past it, yours 4.2.
```

The rows are sorted by points; tables keep their top ten and fold the rest into one "others" row.

## How points are counted

- Every assistant call in a transcript written in the range, subagents included, the way `UsageDigest.Digest` reads
  them now. A call's points are its cache-write tokens times 9.7 per million. Output tokens are left out, as in the fit.
- The meter's own rise across the range comes from the readings in `usage.log` (a window starts at 0, so the window's
  rise is its last reading; a range across a reset adds the windows' rises). The gap is shown as "from elsewhere", the
  digest's "spent elsewhere" line, rather than scaled away: scaling would hide the very thing that says the fit is off.
- The constant is one named value in Core with its source in the comment; a refit changes one line.

## Causes and tasks

- A call's cause is the wake ledger's road for the turn it belongs to (`UsageDigest.CallsOf`): calls after a wake carry
  its cause until the next wake or the user's next message. Keep-warm pings and compactions come from `usage.log`'s
  keep-warm and compact entries, matched to the session and minute, and take those causes over the turn's.
- Deskbar's own: every `WakeLedger` cause that is not `typed` or `user-*`, plus keep-warm, compaction, the manager's
  session and investigators. Yours: `typed` and `user-*`. A call with no cause on record (before the ledger, or a
  session Deskbar did not start) is "unknown" and counted apart, not guessed into either side.
- A session's task is the one Deskbar joined it to; otherwise "manager", "investigator", or "no task, <project>", as
  the digest labels them now.

## Avoidable

- **Keep-warm missed**: a cold reload (a call writing 100K or more after a gap) in a session that had a keep-warm ping
  in the hour before. The ping was meant to keep that cache.
- **Not compacted**: a cold reload of 150K or more with no compaction on record in the two minutes before it, in a
  session Deskbar woke. Since task dc345fc4 a cold wake compacts first; this row shows the ones that did not.
- **Nothing to do**: the digest's empty wake rule (Deskbar's wake, 7 calls or fewer, a point or more).

These are suspects, not verdicts: the table names the time, task and size, and the explainer (or the user) judges them.

## The button

On the bar's usage line ("5h 44% · 4h33m · 3/8 − + · week 7%"), a small round audit button after the week figure, in
the cap stepper's style. The mockup shows the choices:

- **A (recommended)**: a click audits the current window at once; a right-click menu offers "Audit the previous
  window" and "Explain the last audit (Haiku)".
- **B**: a click opens the same menu, with "Audit this window" first.

The audit goes on a task, the investigator's way: a task titled "Usage audit 14:10 to 19:10" in the Deskbar
workspace, assigned to the user, the table as Deskbar's first line, and the task's page opens in the panel. A second
audit of the same window adds a new line to the same task instead of a new task, so a busy afternoon leaves one task.
The audit reads transcripts off the UI thread, as the digest does; the click answers within a second with the task
opened and a "reading transcripts" line, then the table replaces it.

## The pipe command

`deskbar.cmd usage audit [previous | <from> <to>] [--explain]`, listed in `ControlUsage`. It prints the table to the
console as well as putting it on the task, so a session can run it and read the answer without opening anything.
`<from>` and `<to>` are local times today, or `yyyy-MM-dd HH:mm`.

## The explainer

"Explain" starts a short session on the audit task through the investigator's road (`ClaudeSessions.StartInvestigator`:
`claude --bg` in its own folder, dontAsk, the allow list of task show, task comment and the transcript reads), on the
model `usage-explainer-model`, Haiku by default. Its brief: read the table, open the transcripts of the three largest
avoidable rows, and write one comment with what happened and what to change, in at most ten lines. It stops once the
comment is written (InvestigationKeeper's stop). It is never started by itself, only from the menu or `--explain`.
A Haiku pass on a table and three transcript excerpts costs a few tenths of a point.

## Sharing with the investigator

The investigator's digest becomes the audit for its window plus the burst section it has now (trips, the burst's
causes). One report builder, `UsageAudit`, serves the button, the pipe and the investigator, so the numbers agree
wherever they show.

## Checking it

The audit has to reproduce what the by-hand audits found. The ledgers do not reach back far enough for 11-29:
`wakes.log` starts on 11-30 at 13:50 and `usage.log` on 12-01. So:

- **12-01, 16:00 to 21:00** (task 7b445bda's evening audit) is the full check: about 17 of Deskbar's own wakes
  (stall-ask, reserve-resume, machine-busy-resume) between 19:07 and 19:54, each compacting a cold 150K to 305K session
  first, about a point each, carry the rise from 76% to 95%.
- **11-29 morning** (tasks a7604100 and 2da30d5d) is checked on what the transcripts alone give: the cold reloads after
  the 13:18 lift, the share of first calls (38%) and mid-session rewrites (20%), and the 9.7 points per million total.
  Its causes show as "unknown", which is the honest answer for a day before the ledger.

Both become Core tests on trimmed transcript and ledger fixtures, so the numbers stay put.

## Out of scope

- No new trip or alarm: the button is the by-hand twin of the investigator, not a new watch.
- No change to keep-warm, compaction or the pace; the audit only reports on them.
- No history view across days; `<from> <to>` covers one-off looks back.

## How it is built and tested

- Core: `UsageAudit` (pure: calls, ledger entries, usage-log entries and readings in, a report record and its markdown
  out), tests for each section and the two checks above.
- App: `UsageAuditActions` (the task, the off-thread read, the explainer start), the usage line's button, the pipe
  command and its `ControlUsage` entry.
- Docs: the user docs' usage line section and the manual test script.
