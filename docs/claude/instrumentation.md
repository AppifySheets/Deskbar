# Instrumentation, and start with it

This file holds the full text moved out of [CLAUDE.md](../../CLAUDE.md) on 2026-11-29 to make every session's start-up cheaper. CLAUDE.md keeps a short form of each rule and links here; this is the reasoning and history behind it.

Every wrong answer in this project has been a guess, and every right one has come from a
measurement. Four traces exist for that reason, all behind ONE switch: create the marker
file `%APPDATA%\Deskbar\trace.on` and restart. The log is
`%TEMP%\deskbar-trace.log`, appended across restarts, and its first line names which
switch turned it on. An empty log, or one with no `--- trace on` line, was not recording.

- **Clicks** (`ClickTrace`, #48): press, release, row-up, switch, drag-start, drop. Its own
  file's comment carries a reading guide and five worked examples of lost clicks, each with
  the sequence that named the cause. A lost click is an ABSENCE; the missing line names the
  mechanism.
- **Row geometry** (`FloatingBar.DumpRowGeometry`): the bar's width and, per line, the
  columns it was actually given plus where each monitor mark sits. Four rounds of "put the
  hairline in the middle" were argued from screenshots; this settled the last two in a line
  each.
- **Bands and icons** (`FloatingBar.DumpBands`, `IconCache.Trace`): which windows share an
  ordinal family and by what key, and which source answered for each icon at what size.
- **Screen strips** (`ScreenStrip.TraceGeometry`, `ScreenStrips`): per strip, its screen,
  what it asked the shell for and what it was granted, the screen's work area, whether the
  registration stands and how often the guard took it back. That geometry line is written only
  when it changes. The event lines (registration, dock, refused dock with its reason and counted
  apart from repairs, repair, removal, a window moved off a new strip's band) are written once
  per event. A strip that disappears and comes back shows as a removal and a registration for
  the same screen. Nothing is built while tracing is off.

The last three write only when their output CHANGES (the strips' event lines are one per
event), so the log stays readable with tracing on all day. Leave them in; this is the third visit to two of these bugs.

The tasks board also writes one line a minute while background pulses asked it to redraw
(`TasksBoard.TraceCoalesced`, Deskbar task 2241c4ac): `tasks board: N background pulses asked
for a redraw, M queued redraws drawn`. N minus M is the number of full `TasksBoard.View` builds
the coalescing saved in that minute. M can be lower than the queued count, since a redraw the
board started itself (a click, a filter) takes a queued one with it.
