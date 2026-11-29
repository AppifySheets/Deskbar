# Keep held sessions' caches warm until they can run

Date: 2026-11-29. [Deskbar task c7626c04](https://deskbar.app/task#c7626c04-b073-43f8-8d31-512563e1fd12). Builds on
the usage pacing design of task 10bde425,
[Deskbar #755](https://github.com/AppifySheets/Deskbar/pull/755)
(`docs/superpowers/specs/2026-11-29-usage-pacing-design.md`), and is meant as one more step of its plan. Related: task
a7604100 (what used 64% of the window), c14566d4 (compact a big session before a cold resume), a5ec9e35 (show the
usage limits).

## Why

Petre's words: "what if we stop all sessions when we're close to the limit and keep the cache alive until the reset?"

This morning 21 limit resumes cost 40% of a fresh window, mostly because each first call rewrote a whole conversation
(100K to 495K tokens) into a cold cache. The prompt cache lives one hour and every call that reads it restarts the hour.
At the prices in `ClaudePrices` (Opus 5.5: cache read $0.20 a million, 1-hour write $8 a million) a 300K session costs
$2.40 to reload cold and about $0.06 to read warm.

## The probe: a resume within the hour reads the cache

Measured 2026-11-29 with claude 2.1.332. A Haiku session started with `claude --bg` in a trusted temp folder, stopped
with `claude stop`, then resumed twice with `claude --bg --resume <id> <message>`:

| call | gap | read | written | session id |
|---|---|---|---|---|
| start | | 35,564 | 22,331 | 9acacb19 |
| resume 1 | 2 min | 43,446 | 14,828 | 9acacb19 (same) |
| resume 2 | 1 min | 57,923 | 552 | e2bf913f (a fork) |

The 35,564 tokens read on the very first call are the system prompt and tools, shared by every session on the account.
Resume 1 rewrote about 14K of the start's context, resume 2 nothing but its own new message. The id stayed on the first
resume and changed on the second, as the keeper already knows (B5 in `ClaudeSessions.NoteCopy`).

Across every transcript of the last three days (1,326 files, 256 distinct resumes after deduplicating forks):

- same model, gap under an hour: 74 of 75 read the cache, median read about 150K, median write about 11K;
- gap over an hour: 0 of 136 read it, each rewrote about 170K at the median;
- model changed across the resume: 0 of 45 read it, at any gap;
- every write is on the 1-hour lifetime, never the 5-minute one;
- ordinary turns after a 6 to 60 minute pause, as a control: 708 of 708 read it.

So a stop does not drop the cache, Deskbar's SessionStart hook does not break the prefix, and a plain resume (no flags,
same model) inside the hour costs a read of the conversation plus a write of what is new, typically a few K to 15K.

## Where this sits in the pacing design

The pacing design already pauses: its effective cap drops to 0 inside the 15% reserve, held deliveries wait in Deskbar
instead of an inbox, and its queue puts warm sessions before cold ones. It never stops a running turn. So the "stop all
sessions near the limit" half is already there, and this design adds only the other half: while a session waits for a
slot, keep its cache alive if that is cheaper than reloading it later.

That holds whether the wait is the reserve's hold until the reset or an ordinary pace queue in the middle of a window,
so the rule is about any held session, not only near the limit.

## The design

### Which sessions

A session is kept warm while all of these hold:

1. Deskbar holds work for it: a queued resume, a held delivery or a held wake, in the keeper's or the pace's queue. A
   session idle and waiting on Petre, with nothing queued, is not kept warm: nobody knows when he will answer.
2. Its cache is warm now: its last call, read from its transcript (pacing step 2 keeps it per session), is under 55
   minutes old and wrote on the 1-hour lifetime.
3. Keeping it warm is cheaper than reloading it once:

   ```
   round$  = context * read price + new * write price      (one keep-warm call)
   rounds  = ceil(expected wait / 50 minutes)
   reload$ = context * write price
   keep warm while rounds * round$ + growth$ < reload$
   ```

   The expected wait is the time to the window's reset while the pace is 0, and otherwise the queue position times the
   pace's average turn length. `new` is what the call writes: 15K for a session's first keep-warm (resume 1 of the
   probe) and 2K after (resume 2, with room to spare), until the trace lines below measure it. At Opus prices a 300K
   session pays for itself up to about 13 rounds (11 hours); a 50K one for 3; under about 16K, never. `growth$` is
   what the rounds leave behind: each adds a prompt and an "OK" (about 150 tokens) that every later turn of the
   session rereads. Small, but counted, as the pacing session pointed out.
4. The model has not changed since its last call. A resume never passes `--model` (any flag forks it, and a different
   model misses the cache entirely). Deskbar cannot always tell in advance which model a resume runs on, so the reply
   settles it: a keep-warm call that wrote most of its context instead of reading it was a miss, and that session is
   not kept warm again until its next real turn.

### The call

About 50 minutes after the session's last call, Deskbar issues the plain resume it already uses,
`claude --bg --resume <id> <message>`, with a fixed message opening with a new SessionBriefing marker, so the prompt
hook treats it as Deskbar's own (as it does the comment opener):

```
Deskbar keep-warm: your prompt cache is being kept alive while Deskbar holds your work. Reply with the single word
OK. Do not use tools and do not continue your work; Deskbar resumes you when there is room.
```

A keep-warm resume is a real turn and Deskbar's hooks run on it, so they must recognise it and stay out of its way.
While a keep-warm call is in flight for a session id (and on any prompt carrying the marker):

- SessionStart and UserPromptSubmit add no context, so a round adds a prompt and an "OK", not the task briefing again;
- nothing is delivered: no inbox, no held delivery, no keeper continue message, and the Stop hook's waiter hands the
  session nothing. Otherwise "reply OK" would turn into real work that never went through the pace, the same leak the
  pacing design closes for the inbox;
- the session is left out of `ClaudeRunning` and of `perBusy`'s busy count, by session id, so it takes no slot and does
  not make one session's burn look cheaper.

When the Stop hook reports the reply, Deskbar runs `claude stop` on it, so the keep-warm never holds a process. If the resume came back under a new
id, the copy is claimed as `NoteCopy` already does, and the next round resumes the copy.

Keep-warm calls are not turns: they take no slot, run one at a time through their own small queue, and do not change
the task's status line, its "waiting" state, the stalled-ask clock or the keeper's grace. Their cost comes off the
pace's `left` like an admitted reload, so the meter stays honest.

### The budget

A keep-warm call refused at the limit is wasted and the cache goes cold anyway, so they need room. The pacing design's
15% reserve is the one thing Deskbar's automatic work never touches, and it stays that way: Petre keeps all of it.
Instead the keep-warm budget is set aside from `left` before the pace spends it,

```
left = 100 - reserve - warm set-aside - used - reloads admitted but not yet read
```

so the pace reaches 0 (the hold) that much earlier, and the set-aside is then spent on keep-warm calls during the hold.
The set-aside is the projected cost of keeping today's candidates warm to the reset, recomputed with the pace, with two
limits:

- at most 8% of the window per window. Thirty 300K sessions kept for five rounds cost about $14.50
  (about 8%, at the $1.84 a percent measured this morning) and save about $72 (39%) at the reset. When the budget
  cannot cover every candidate, Deskbar drops the one with the worst `reload$ / (rounds * round$)` first;
- none once the five-hour window is at 97% or more, so Petre's own last turns are never refused because of them.

When the reset comes, the held sessions are admitted by the pace as designed, warm ones first, and their first call
reads instead of rewrites.

### The manager

Petre (2026-11-29, through the parent task): "keep it warm, or compact, or whatever needs to be done". The manager is
started and woken by `ManagerActions` and `ManagerSession`, not the keeper, so it needs its own wiring, but the same
rules:

- It is paused with everything else. While the pace is 0 it sends no event wakes (the pacing design already holds them
  inside the reserve; this makes the hold explicit for the whole pause). Its wake of 34 tasks at 20:14 on 28 November
  used 41% of a window in 28 minutes, which is the case this guards against. Petre's own messages to it still go
  through, as in the pacing design.
- It is a keep-warm candidate for the whole hold, not only while a wake of its own is held: Petre can write to it at any
  moment, and its context is usually among the biggest on the machine. The cost rule still applies, with the expected
  wait taken as the time to the reset.
- The keep-warm call goes through the manager's own resume path (the bare `claude --bg --resume <full id>` of
  `ManagerActions`, with the keep-warm message), and its hooks deliver nothing on that turn: no held event, no page
  message, no wake.
- If it went cold anyway (the PC off, a model change), compaction before its next resume is the compaction task's
  call. The manager's resume is not the keeper's, so `ResumeCompaction.Wanted` has to be asked from the manager's
  resume path too.

### Seam with compaction (task c14566d4)

A warm session is never compacted before its resume: the warm read is cheaper than the compaction call. Compaction is
for sessions that went cold anyway (the PC off over a reset, a wait too long to be worth keeping, a model change).

### What Petre sees

- The bar's usage line adds the count while any are kept warm: "5h 87% · resets 16:10 · pace 0 of 5 · 12 kept warm".
  Its tooltip names the spend so far, "keep-warm $1.40 (0.8%), saves about $28 (15%) at the reset".
- Manage, beside the pacing boxes: "Keep held sessions' caches warm" (on by default) and its budget percent.
- `deskbar.cmd usage` lists the kept sessions with context size, next keep-warm time and the saving. Pipe commands
  `usage-keep-warm on|off` and `usage-keep-warm-budget <percent>`, each with its ControlUsage line.
- Every keep-warm call writes a trace line with the read and written tokens of its reply, so a miss shows at once.

## What it cannot do

- Nothing for a PC that is off or asleep over the reset: no calls can be made.
- Nothing once the limit is already hit (every call is refused), which is why it rides on a set-aside planned ahead
  rather than reacting to a limit error.
- Nothing for the weekly limit; it spends a little of it.

## What is my call

1. It is a step of the pacing work, after its step 4, not a second switch: the pause is the pace's hold.
2. Only sessions with work held for them are kept warm, never ones waiting on Petre.
3. The budget is set aside from `left`, not taken from Petre's reserve, capped at 8% and stopped at 97%. The cost: on
   a busy window Deskbar's own work stops up to 8 points sooner, to save up to about 39% of the next window. The other
   way, spending from the reserve, keeps working time but leaves Petre as little as 7% of his own room; that is his
   choice to make, not a side effect, so the default is the set-aside.
4. Deskbar stops the session after each keep-warm reply, so nothing stays resident.

## The plan

One pull request after pacing step 4, since it needs the meter, the held queue, the per-session last call and the
reserve: the selection and cost rule in Core with tests (warm, cold, model change, the break-even, the budget and the
97% stop, the drop order), the keep-warm queue and the call in ClaudeSessions, the hook silence for keep-warm resumes,
the copy follow-up, the bar text, Manage box and pipe commands, and one live check in
`docs/superpowers/notes/manual-test-script.md`: hold a small session with the pace at 0, watch two rounds read the
cache in the trace.

## The build comes first, the pace takes over later (2026-11-29)

Petre, on task 2da30d5d at 10:33: "i want that solved, including keeping the cache asap". So keep-warm is built now, on
what main already has, instead of after pacing steps 3 and 4. Where this section and the sections above disagree, this
one is what is built; the pace takes over the budget when it lands.

What is on main to build on: the usage meter of pacing step 1 (`UsageMeter`, read every minute), the cap and its
queues in `ClaudeSessions` (queued starts, queued resumes, held wakes, inbox deliveries held at the cap), and the
per-session calls `UsageReader` parses from transcripts.

### Which sessions, for now

1. A session whose task has an open question (`task ask`, a dialog's question, a deploy hand-over): the task waits on
   Petre, not done or closed. It stays a candidate until the question is answered or settled (his comment, a merge
   that settles it, an answer button, `task answered`) or the task is done or closed, each of which takes it out at
   once; and at most 48 clock hours after the ask, a lapse that falls on a Saturday or Sunday moved to Monday noon
   (`KeepWarm.LapseOf`), whichever comes first.
2. A session with work the cap holds for it: a queued resume, a queued wake or a held delivery, counted from when the
   hold began.

Both still need a warm cache now (last call under 55 minutes ago, on the 1-hour lifetime) and the cost rule below.
The manager waits for the pace's hold; its cold side is compacted by task a9ca4329.

#### Why the ask rule changed on the day it was built

The first draft kept an asking session warm for 3 hours after the ask, from the reply times in tasks.json since 15
November: of 653 asks, 298 drew a comment from Petre, 191 within the hour, 37 in one to three hours, 55 in three to
twelve, 15 later. Petre asked "why not until I respond?", and pointed out that asks made while he sleeps get answered
ten hours later, so a window in clock hours lets exactly those go cold. Then: "i want to answer every question or close
the task". The 355 asks that drew no comment overstated how many go unanswered: the count saw comments only, while a
merge, an answer button or closing the task answers a question too. So the 3-hour window went, and a session is kept
until its question is settled, limited by its own cost (below). His last word on it, "let the sessions that are waiting
for longer than 24 hours or so lapse", then "48 hours instead of 24? maybe over the weekends?", is the 48-hour stop
with its weekend move. A session that lapses is reloaded cold when he answers; if
it is big, the resume compacts it first (`ResumeCompaction`, task c14566d4). That holds for an idle background session
with a live waiter too: `CommentWake.Plan` stops and resumes it with the message when `ClaudeSessions.CompactsFirst`
says so (task 9368d342), so no stop at the lapse is needed. Only a session in a VS Code panel or a terminal keeps the
inbox road and reloads uncompacted, since stopping it would close Petre's window.

### Cost in meter points, not dollars

The meter fit on task 2da30d5d: about 9.7% of the five-hour window per million tokens written to the cache, with reads
near zero. So a round costs what it writes and a cold reload what it rewrites:

```
round%  = written by one keep-warm call * 9.7 per million   (15K the first time for a session, then what its last round wrote)
reload% = context * 9.7 per million
keep warm while (round% of its rounds since the ask, or since its hold began) + round% <= reload%
```

A 300K session's reload is about 2.9 points; a round about 0.15 the first time and 0.02 after, so it could be kept for
about 150 rounds, longer than the 48-hour lapse. A session under about 15K never pays for its first round. Once its
rounds would cost more than one reload, letting it go cold and reloading it once is cheaper.

### The budget, for now

In place of the pace's `left`: keep-warm writes at most a fixed 5 points per five-hour window (the meter's window,
counted from Deskbar's own estimate of each call, replaced by the measured write once the reply is read), and none
while the meter reads 97% or more, or a window is already limited (a call then is refused and the cache goes cold
anyway). When the budget cannot cover every due round, the biggest reload goes first. A round whose reply read less
than half of its prompt was a miss, and that session gets no more rounds until its next real turn.

### Mechanics, unchanged from above

The marked message; hooks that add no context and deliver nothing on that turn; no slot, not counted as running; no
change to the task's status line, waiting state, question or stalled-ask clock; `claude stop` after a resumed session
replies; a copy claimed as `NoteCopy` does. A session still alive and idle with Deskbar's waiter gets the keep-warm
message the way a comment reaches it, not a second `--resume`, which would fork it. A round never compacts: it goes to
a warm session only, and neither road passes through the compacting wakes.

Only background sessions are kept warm. A session listed in a VS Code panel or a terminal gets no round at all
(`KeepWarm.RoadOf`): Petre would see the wake and the "OK" in a window he reads, and it cannot be stopped from outside
without closing that window. A session not listed is resumed with `--bg` for the round, so it runs in the background
whatever it ran in before.

After the review (2026-11-29) a round also never goes to a session whose transcript tail holds what held work reads:
a cut-off turn, an API error, a stop on the limit's wrap_up note, or a session holding itself on a limit
(`KeepWarm.Blocked`); and the readers of a session's last turn skip rounds (`KeepWarm.WithoutRounds`). The candidate
is judged again from the board and its tail right before the call.
