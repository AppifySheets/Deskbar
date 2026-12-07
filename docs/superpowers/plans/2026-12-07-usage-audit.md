# Usage audit: plan

[Deskbar task 1fa9d1fd](https://deskbar.app/task#1fa9d1fd-6d61-48ab-82f4-ed8efb108bc3). Design:
`docs/superpowers/specs/2026-12-07-usage-audit-design.md` (option A of the mockup: a click audits, right-click for the
previous window and the explainer).

## Decisions made while planning

- The explainer runs on Haiku by a constant (`UsageAudits.ExplainerModel`), no setting: one more knob nobody asked for.
- The explainer ends with `task ask` (what happened, what to change, at most three options), so the investigator's
  keeper stops it once its question is up, exactly as it stops an investigator. Its records live apart from the
  investigations' (`AppState.UsageExplainers`) so an explainer never counts as an open investigation that swallows a
  real trip.
- The pipe answers at once with the task it wrote on; the table follows a few seconds later, as the digest does. A
  session reads it with `task show`. No blocking read on the pipe's thread.
- Keep-warm pings and compactions before a resume have no wake reason of their own, so their calls show as "typed".
  The audit takes them from `usage.log` (keep-warm and compact events, by task and minute) and names them.
- A call before the wake ledger's first entry is "unknown", never "typed".
- The pace line says what was spent past 85% (the reserve's normal line), by side.

## Steps

1. Core `UsageAudit` (pure): range, causes with the usage-log overrides, points, the meter's rise, by side, by cause,
   by task, avoidable, keep-warm, compaction, pace, markdown. Tests in `Deskbar.Core.Tests/UsageAuditTests.cs`.
2. Core `UsageAudits` (pure): the current and previous window from the reading and the log, parsing the pipe's range,
   the task's title, the explainer's brief and start arguments, records kept 14 days. `AppState.UsageAudits` and
   `AppState.UsageExplainers`, `WorkspaceManager` setters. Tests.
3. Pipe: `usage audit [previous | <from> <to>] [--explain]` in `RemoteControl` and `ControlUsage`. Tests.
4. App `UsageAuditActions`: the task (new or the same window's), the off-thread read (the investigator's transcript
   reader, moved to a shared helper), the note, opening the page, the explainer's start and keeper.
5. The investigator's digest gets the audit of its window as a second note.
6. The bar: the audit button after the week figure, the right-click menu.
7. Docs: user docs' usage line, the manual test script (UA1 to UA6).
8. Checks: run the audit on 12-01 16:00 to 21:00 and on 11-29 from the real logs; compare with the by-hand findings.
