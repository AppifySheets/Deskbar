# Open threads

This file holds the full text moved out of [CLAUDE.md](../../CLAUDE.md) on 2026-11-29 to make every session's start-up cheaper. CLAUDE.md keeps a short form of each rule and links here; this is the reasoning and history behind it.

- The README's hero screenshot is many versions behind: it predates groups, the caption
  gutter and the monitor hairlines, so it no longer shows what the bar looks like. It cannot
  be recaptured while Petre's own bar shows a workspace named after a colleague. **No real
  people's names in this repo**, screenshots and commit messages included.
- Commit `033f2bd` still carries a colleague's name in its message and is now on `main`, so
  fixing it means rewriting published history. Parked; Petre's call.
- No UI removes a roster entry (that lived on the deleted Windows tab), so a wrong one needs
  hand-editing `%APPDATA%\Deskbar\state.json`.
- `TitleToken.cs` is written and tested but wired to nothing: the "open the editor, then
  load a folder" late-placement idea.
- `Workspace.Color` has a picker now (#97: the palette, plus a Custom… entry opening
  Windows' own `ChooseColorW`); the default still comes from `WorkspacePalette` by position.
- The bar's icon lanes wrap against the bar's own width, so at a narrow width busy rows grow
  TALLER rather than wider. The three-icon floor is divided by the number of screens sharing
  the line, or it clips instead of wrapping (#58 and its regression in 1.8.0).
