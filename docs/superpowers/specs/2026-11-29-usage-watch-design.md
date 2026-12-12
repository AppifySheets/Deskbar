# Watch token use, hold on a burst, and start one investigator

Date: 2026-11-29. [Deskbar task 0cc165aa](https://deskbar.app/task#0cc165aa-4026-44d1-a7e3-305efa4a8f65), a subtask of
the 64% limit investigation ([Deskbar task a7604100](https://deskbar.app/task#a7604100-d3ba-4db0-9d56-e5d874bf307f)).
Status: design, waiting for the user's approval. Nothing is built.

## Why

Petre's words: "deskbar could monitor token usage / limits and if it suspects abnormal growth, it starts that
investigator session". This replaced an earlier idea, a tracker session started fresh every few minutes, which would
have spent money on every round whether or not anything was wrong.

On the morning of 2026-11-29, 62% of a fresh five-hour window went in 18 minutes across 33 sessions, and nobody knew
until Petre saw the number. Finding out where it went took a session an hour of reading transcripts. Most of that
reading was mechanical: sum every call by session, find what woke each session, measure each first call's reload. Code
can do that part for nothing, at the moment it happens. What needs a model is the judgement on top: was it waste, and
what should change.

## Where it sits

This design is built on the usage pacing design of
[Deskbar task 10bde425](https://deskbar.app/task#10bde425-aae2-4674-acbd-e3ef1fe061bf)
([Deskbar #755](https://github.com/AppifySheets/Deskbar/pull/755), `2026-11-29-usage-pacing-design.md`) and does not
repeat it. From that design it takes:

- the meter: the real five-hour and weekly utilization from the probe's `rate_limit_event`, read on a schedule
  (measured again here at 07:52 UTC: 19% used, resets 12:10 UTC, $0.0006 a reading);
- dead reckoning between readings: every transcript of the window summed every 30 seconds, the manager's and untasked
  sessions' included, with k, the dollars that make one percent of the window, learned from readings;
- per session, the last call's prompt size and the last cache write's lifetime, so a cold reload can be recognised;
- the effective cap behind `ClaudeSessions.Cap`, with its leaks closed (inbox deliveries, the manager's event wakes,
  `task go` and `task open-session` from a pipe caller).

The pace keeps Deskbar's own wakes from burning the window too fast. It does not see a runaway session that is already
running, Petre's own bursts, use on claude.ai or another machine, or a Deskbar wake road that fires when it should not
(the stall nudge that fired on limit-stopped sessions this morning). Those are what this design watches for.

Other tasks that meet it:

- [Deskbar task c7626c04](https://deskbar.app/task#c7626c04-b073-43f8-8d31-512563e1fd12) (pause near the limit, keep
  caches warm): its pause is the same hold as below with a different trigger, the window close to full. One hold, two
  triggers.
- [Deskbar task 57d6d241](https://deskbar.app/task#57d6d241-dc8c-4867-9312-ccd529236092) (`task costs --since`): the
  wake ledger below gives it its window and its "woken by" column.
- [Deskbar task a5ec9e35](https://deskbar.app/task#a5ec9e35-892c-4c48-84bf-f684698ca998) (show the usage limits): closed
  by the pacing design's first pull request. This design adds one word to that bar line while a hold is on.

## 1. The wake ledger

Today Deskbar does not record why a session started a turn. Some roads write a thread line ("Resumed, since the usage
limit it stopped on is over"), some only a trace line, watch nudges and deploy checks nothing at all. The parent task had
to reconstruct the cause of each turn from message text.

So every road that starts or wakes a session records one entry: session id, task id, time, and the reason, one of

| Reason | Road |
| --- | --- |
| `limit-resume` | the keeper, after a usage limit lifted |
| `keeper-resume` | the keeper, any other resume |
| `stall-ask` | the stalled ask |
| `deploy-check`, `deploy-notice` | DeployWaits and its notices |
| `watch-nudge` | the repo watcher's pull request nudges |
| `set-aside`, `parked` | the Stop hook's nudges |
| `manager-wake` | the manager's event wakes |
| `manager-comment`, `user-comment` | CommentWaker, by author |
| `queued-start`, `user-start`, `recurring` | `ClaudeSessions.Start` by caller, and RecurringRunner |
| `pipe-go` | `task go` or `task open-session` sent with a session id |

The entries are recorded where the road already funnels: `CommentWaker.Deliver`, `ClaudeSessions.Wake`, `WakeNow`,
`Launch`, `ManagerActions.Wake`. A turn with no entry in front of it is `typed`: someone wrote in the session's own
terminal. The ledger lives in memory and in a small file in the state folder, one line per entry, pruned after seven
days, so a Deskbar restart in the middle of a burst does not lose the causes.

Attribution is plain: a session's calls belong to the last entry before them, until its next Stop.

## 2. The signals

Computed by a pure `UsageAlarm` in Core every 30 seconds, on the dead-reckoned sum the pacing design already makes. It
costs nothing beyond that sum. All amounts are points of the five-hour window, converted with k.

| Signal | Trips when | This morning |
| --- | --- | --- |
| Fast burn | 15 points or more in the last 15 minutes | tripped about 4 minutes in |
| Reload storm | 5 or more cold reloads of 100K tokens or more within 10 minutes | tripped within the first few minutes (21 reloads in 6) |
| Runaway | one session spends 6 points or more in 15 minutes | not tripped (the worst was 2.3) |
| Empty wakes | 3 or more of Deskbar's own wakes in 30 minutes ended within 7 calls, at 1 point or more each | tripped (15 woken sessions made 7 calls or fewer) |
| Early limit | a limit refusal, or a reading of 95% or more, with more than 90 minutes left to the reset | the day before, three times |
| Spent elsewhere | the reading rose 10 points or more beyond what this machine's transcripts explain, between two readings | not seen yet |

The numbers are first guesses, set from the one morning measured. Each is a setting (one pipe command,
`usage-alarm <signal> <value>|off`), and the first weeks run with the trace on so they can be moved.

"Spent elsewhere" is the one signal only the real reading can give: claude.ai and other machines spend from the same
window, and no transcript here sees them. The investigator cannot dig into it; it only says so.

## 3. The hold

When fast burn, reload storm or early limit trips, Deskbar holds its own automatic work at once: the pacing design's
effective cap is forced to 0 for every road in the table above except Petre's own (`user-comment`, `user-start`, his
clicks). Nothing that is running is stopped or interrupted: a turn cut short wastes the context it already paid for.

Runaway, empty wakes and spent elsewhere do not hold. The first two are about particular sessions and the third is not
this machine's doing; a global hold would only punish the rest.

The hold shows on the bar's usage line as "held" with the reason in the tooltip. It ends when Petre releases it (the
investigator's question offers that, and `usage-hold off` does the same from the pipe), or by itself 30 minutes after
no hold signal is tripped any more. Held wakes are not lost: the keeper's queue, deploy checks and watch nudges come
round again, as they do under the pacing design's cap.

The near-limit pause of task c7626c04 is the same hold, with its own trigger and its own end (the reset). The two do
not stack: one hold, and its tooltip lists every reason that holds it.

## 4. The investigator

When any signal trips and no investigation is open, Deskbar:

1. adds a task in the Deskbar workspace, assigned to Claude, titled after the signal ("Usage alarm 10:04: 18 points in
   15 minutes");
2. writes the digest as Deskbar's first line on it. The digest is code, not model output: the window (start, reset,
   used, k), the signals that tripped with their numbers, a table by wake reason (sessions, points, share), the top ten
   sessions in the burst (task, reason, calls, first call's reload in tokens and points, points in total, transcript
   path), the empty wakes, and the points spent elsewhere. This is the table the parent task's session built by hand;
   with the hold, it is often all Petre needs;
3. starts one session on that task.

The session:

- runs on Sonnet (`usage-investigator-model`, Haiku possible). It runs a few times a month at most, and its whole value
  is the judgement Haiku is weakest at: the parent's finding that the stall nudge counted limit time as stall time was
  a bug spotted in the timestamps, not a sum;
- runs in a folder of its own under the state folder, like the manager, with no repository's CLAUDE.md, MCP servers or
  skills. A lean Haiku start measured 34K tokens of prompt against 45K to 90K for a normal start;
- is uncapped and is not held by the hold it may have caused;
- has, through `--allowedTools`: Read on `~/.claude/projects` (transcripts) and on its own task's files; Bash on the
  shim for `task show`, `task cost`, `task costs`, `task family`, `usage`, `usage alert`, and its own task's
  `comment`, `ask`, `status-line` and `done`; and `claude agents --json`. Everything else is disallowed, the Agent tool
  included, so its cost stays bounded.

Its brief, in its first message: check the digest against the transcripts of the top sessions (their tails, not whole
files); say for each whether it did real work, reloaded and found nothing, looped, or was woken by a road that should
not have fired. Then one of two endings:

- Nothing abnormal (the burst was real work Petre started, say): it writes a one-line finding on its task and marks it
  done. No alert. The hold ends by itself as above.
- Something abnormal (waste, a loop, a Deskbar road that fired when it should not, spend from elsewhere): it asks Petre
  one question on its own task with what to do, at most three options, for example "release the hold", "keep holding
  until the reset", "stop the session of task X", "add a task to fix the stall nudge". Then it tells the manager,
  with `usage alert`, a short line saying what it found and where to answer.

It then stops.

### Telling the manager

Petre asked for this: "if abnormality is found by the investigator, it should tell the manager to alert me".
`usage alert` (stdin, accepted only from the investigator's session and only once per investigation) makes Deskbar wake
the manager with a message of its own kind, "Deskbar wake. Usage alert: ...", carrying the finding, the points spent
and a link to the investigation's task. The manager then puts it in front of Petre the way it raises anything, on its
question line at the top of the bar, and he answers on the investigation's task, where the options are.

This wake is exempt from what normally keeps the manager quiet: the 30 minutes between its event wakes, the pacing
design's reserve stop and this design's own hold. A busy manager gets it in its inbox, read at the end of its turn.
When no manager session runs today, Deskbar does not start one for this; the investigation's own question is on the bar
anyway, and Deskbar marks it urgent so it sorts first.

It must never stop, resume or message another session, release or extend the hold, change a setting, edit any file,
touch git, or change any other task. When Petre answers, it may do exactly what he chose, if that is one of: release the
hold, stop the named session (`task close <id> --stop-claude`), or add a backlog task with its findings. Anything else
it hands back to him.

Deskbar stops the session once its question is up; its context is small, so a reply resumes it cheaply.

## 5. Cooldown

- One investigation at a time. While its task is open, a further trip, of any signal, adds a Deskbar line with the new
  numbers to that task and starts nothing.
- Amended 2026-12-12 (Deskbar task e8bdad42): once its question has been up for an hour, it no longer counts as the
  open one. Its question stays for the user, and the next trip starts an investigation of its own, under the cap below.
  The 17:52 alarm of 8 December had waited four days and taken twenty unrelated trips as lines nobody read.
- After it closes, the same signal starts no new one for 60 minutes; a different signal can start one after 15.
- At most four a day (a setting). The fifth trip of a day writes the digest on a task and starts no session.

## 6. Cost

- While nothing trips: nothing. The meter and the dead reckoning belong to the pacing design (about $0.09 of probes on
  a busy day); the signals run on its sums; the ledger is a line per wake.
- The digest: nothing; it is code.
- One investigation, estimated: a lean start (34K tokens) and about ten calls reading transcript tails, growing to about
  80K. On Sonnet 5.5, about $0.60 API-equivalent, which is about 0.3 points of a window at this morning's k. On Haiku
  5.5, about $0.05. The first live runs write their tokens and dollars to the trace, so the estimate is checked.
- The manager alert: one manager wake per abnormal finding. The manager runs on Fable, so a wake after its cache went
  cold rewrites its whole conversation; at a 150K manager context that is about $2.40, a little over one point. Warm,
  a few cents.
- A day at the cap of four: about $2.40 on Sonnet, plus up to four manager wakes. A burst that trips the alarm costs 15 points or more, about $28.

## Out of scope

- The pace itself, the meter and the closed leaks: task 10bde425.
- Keeping caches warm near the limit: task c7626c04. It shares the hold.
- Compacting a session before a resume: [Deskbar task c14566d4](https://deskbar.app/task#c14566d4-3b28-49b6-aee4-294fdbec2bcc).
- Anything about the weekly window beyond what the pace does.

## How it is built and tested

After the pacing design's steps 1 to 3 (the meter, dead reckoning, the pace and the leaks), because the signals need the
30-second sum and the hold needs the closed leaks. Two pull requests:

1. The wake ledger, the signals and the hold. Core, pure and tested: `WakeLedger` (attribution, the `typed` case,
   pruning), `UsageAlarm` (each signal from a list of calls, readings and ledger entries, including this morning's calls
   as a test fixture, which must trip fast burn, reload storm and empty wakes and not runaway), the hold's start, end
   and reasons. App: recording at each road, the hold on the effective cap, "held" on the bar, `usage-hold` and
   `usage-alarm` on the pipe with their ControlUsage lines, the trace lines.
2. The investigator. Core: `UsageDigest` (the tables, tested on the same fixture) and the brief. App: the task, the
   start with its folder and tool lists, the stop once it asks, the cooldown, the trace of its cost, and `usage alert`
   with its manager wake (Core: the wake's message and its exemptions in `ManagerWakes`).

Each has a `## Release notes` section and a live check in `docs/superpowers/notes/manual-test-script.md`. The live
check for the alarm cannot wait for a real burst: a pipe command `usage-alarm test <signal>` trips a signal by hand.
