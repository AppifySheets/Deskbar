<!-- The hero capture floats to the right of the opening text; align="right" is one of the few
     layout attributes GitHub keeps. It is a PrintWindow render of the live floating bar (a
     plain screen copy skips its layered window), taken at "BarScale": 1.2 on a 150% display,
     410 pixels wide. width="273" is two thirds of that, so a 150% screen draws it pixel for
     pixel with the text at its real weight, and other screens scale it once, cleanly. Only the
     bar's own window is captured, nothing of the desktop behind it, and its corners keep their
     real alpha. No real people's names: the one window title that carried one was shown as
     plain "Beeper" through Rename this window for the capture and restored straight after.
     Keep this comment and the img in one unbroken run of lines; a blank line inside an HTML
     block ends it early and GitHub then shows the rest as text. -->
<img align="right" src="docs/images/bar-floating.png" width="273" alt="The floating bar, top to bottom: a header with the Start and Search buttons and the back and minimise buttons; the taskbar's pinned apps; then one row per workspace with its name above the icons of every window in it, some with tab counts and the time spent there. The current workspace's row is tinted and ringed and lists its windows with their titles; the rows you came from are ringed in dashes and dots. Groups of workspaces have a line down their left edge. At the bottom, CPU, memory, disk and GPU usage, the track now playing with its controls, and a strip with the tray chevron, wifi, a volume dial, the bell, the input language and the clock." />

# Deskbar

*The taskbar for your virtual desktops.*
*Name them, colour them, see every desktop's windows at once, and switch with one chord.*

<p><img src="https://img.shields.io/badge/platform-Windows%2011%20%C2%B7%20x64-0078D4" alt="Platform: Windows 11, x64" /> <img src="https://img.shields.io/github/v/release/AppifySheets/Deskbar" alt="Latest release" /> <img src="https://img.shields.io/badge/.NET-10-512BD4" alt=".NET 10" /></p>

<p><em>Everything you have open, one row per workspace, every desktop at once. Click an
icon to jump to that window from anywhere, click it again to put it away, drag it to another row
to move the window there. Floating here; it also docks to a screen edge, or across two.</em></p>

**Deskbar is a layer over Windows' own virtual desktops.** Every workspace *is* a real
virtual desktop. Windows keeps doing the window management it already does well, and
Deskbar adds what it never had: names, colours, one chord to switch, memory of where each
window belongs, and the bar on the right, which shows the windows of *every* desktop at once instead of
only the one you are standing on.

Nothing is hidden by trickery. Quit Deskbar and your windows are still sitting on their
desktops, reachable through Task View exactly as before.

This is a product of love, refinement and sophistication. I built it for myself and it is on my screen all day,
every day. It has changed on most working days since the first commit in August 2026, nearly four
hundred commits so far, and most of them are small: a ring a pixel off, a fade that started too
soon, a click lost under load, a hairline that wandered from row to row. That is deliberate. A bar
you look at all day has to be exactly right or it grates, so the tiny details get the attention,
and I fine-tune it for my own use first. If something here seems oddly specific, that is why.

> **Windows only, by design rather than by omission.** The whole app is built on Windows'
> virtual-desktop COM API and the taskbar's native per-desktop filtering. macOS and Linux
> organise windows on different models, so there is no port waiting to be written. If you are
> not on Windows 11, this is not the tool for you.

Group your running apps into workspaces, one per project, so **Work**, **Personal** and
**YouTube** each keep their own windows. Move between them with `Win+Ctrl+Tab`, the way
`Alt+Tab` moves between windows: hold `Win+Ctrl`, tap `Tab` to walk your workspaces in
most-recently-used order, release to land. One tap takes you back to wherever you just were.
Or click a row on the bar.

**They stay out of each other's way.** While you are in one workspace, its windows are the only
ones on your taskbar and the only ones `Alt+Tab` walks through. Everything else is still running,
still untouched, just not in front of you. A screen share of one workspace shows nothing of the
others. That separation is Windows' own: the taskbar has always filtered per desktop, and
Deskbar makes the desktops worth using.

You come back to a workspace with everything still open and still where you put it, because
nothing was ever closed or minimised, and **focus lands on the window you were last using
there**, so you arrive typing rather than hunting. Workspaces survive reboots.

## Install

**Requirements:** Windows 11 (build 22000 or newer) on x64. The download from GitHub also runs
on Windows Server 2022 (build 20348), for example a terminal server. Nothing else: the download
bundles the .NET runtime. On Windows 10 (version 2004 or newer) it starts without virtual
desktops: no bar and no switcher, only the tray, Settings, the tasks and the server role, so an old
Windows 10 PC can still run Claude sessions for your main one. Older Windows is refused.

<a href="https://apps.microsoft.com/detail/9PJX26NGFPNF"><img src="https://get.microsoft.com/images/en-us%20dark.svg" width="200" alt="Get it from Microsoft Store" /></a>

Deskbar is free for personal use, from the Store or as the exe below, and every feature works in
both. If you use it for work, Deskbar Pro is US$18.99 once, with priority support; see
[Deskbar Pro](#deskbar-pro).

1. Download the `Deskbar-…-win-x64.exe` attached to the
   [latest release](https://github.com/AppifySheets/Deskbar/releases/latest). The file
   carries its version in the name, so two of them can sit side by side and you can always
   tell which one you are running.
2. Put it somewhere permanent. `C:\Users\<you>\Programs\Deskbar\` is a good choice.
   **Not** your Downloads folder: see the note below.
3. Double-click it. Deskbar opens no window at startup; it goes straight to the notification
   area (the tray) and puts the floating bar on screen.
4. Right-click any empty part of the bar and choose **New workspace…** to create your first
   workspace. Left-clicking the tray icon opens Settings, where the settings are.
5. In Settings, tick **Start Deskbar with Windows** if you want it always running.

There is no installer and no admin rights are needed. Deskbar writes nothing outside your own
user profile:

| What | Where |
|---|---|
| Workspaces, groups, colours, rules, window names, icon order, placement memory, and the bar's size, place and settings | `%APPDATA%\Deskbar\state.json` |
| Time spent per workspace | `%APPDATA%\Deskbar\time.json` |
| When each window was last used, for the icon fade | `%APPDATA%\Deskbar\last-used.json` |
| The command-line shim scripts call (rewritten at each start) | `%APPDATA%\Deskbar\deskbar.cmd` |
| The Claude Code skill, when Claude Code is installed and the setting is on | `%USERPROFILE%\.claude\skills\deskbar\SKILL.md` |
| ...and the merge-commands skill, while sessions keep tasks (the pull requests waiting on your merge, for the repo a session works in) | `%USERPROFILE%\.claude\skills\merge-commands\SKILL.md` |
| ...its hooks (Notification and Stop; SessionStart, UserPromptSubmit and SessionEnd while sessions keep tasks), beside your own | `%USERPROFILE%\.claude\settings.json`, running `%APPDATA%\Deskbar\claude-hook.cmd` and `claude-task-hook.cmd` |
| "Start with Windows", when enabled | the `Deskbar` value under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` |

If `state.json` ever fails to parse, the broken file is kept beside it as `state.json.bak` and the
app starts clean rather than refusing to start.

> **Making the bar bigger or smaller.** It draws at 90% by default. Set `"BarScale"` in
> `state.json` to anything between `0.5` and `2.0` and restart Deskbar. There is no setting
> in Settings for it yet.

> **Why the file's location matters.** "Start with Windows" records the *path* of the exe you ran
> it from. If you later move or delete that file, Windows keeps trying to launch it from the old
> place and Deskbar silently stops starting. Pick a home for it before enabling that option.
> Updates look after this themselves: the entry is re-pointed at whichever exe you last started.

Only one copy runs at a time. Starting a second one shows a dialog and exits. After a crash,
Windows Error Reporting restarts the app, provided it had run for at least a minute; a clean
Exit from the tray stays final.

**To uninstall:** untick "Start with Windows", exit from the tray menu, delete the exe, and, if
you want your settings gone too, delete `%APPDATA%\Deskbar`.

### From the Microsoft Store

Deskbar is [on the Microsoft Store](https://apps.microsoft.com/detail/9PJX26NGFPNF), free. The
Store copy and the exe on GitHub are the same program with the same features; the difference is
how they install and update, and that Deskbar Pro is bought in the Store copy.

The Store copy installs and updates through the Store, and it starts with Windows through a
startup task that **Start Deskbar with Windows** in Settings turns on and off. It writes no Run
value and no Start menu shortcut of its own making. It also puts `deskbar` on your PATH, so
`deskbar windows` and `deskbar help` work from PowerShell, cmd and Git Bash. The
`deskbar.cmd` in `%APPDATA%\Deskbar` is still written and points at that command, so scripts
that call it keep working. `deskbar version` prints the running build's version and whether it
is the packaged Store copy.

If the GitHub copy was already on the machine, the first start of the Store copy removes that
copy's "Start with Windows" entry and its Start menu shortcut, once, so you do not get two bars
at login. It does not delete the exe. To go back to the GitHub copy, untick the box in the
Store copy's Settings (or remove the Store copy), then tick it in the GitHub copy's Settings.
Nothing turns autostart back on by itself. While the Store copy is installed, a note under the
box in the GitHub copy's Settings says that ticking it starts both.

Only one copy runs at a time. Starting the other while one is running shows a dialog that says
which one is running: the Store copy, or the copy at a folder. Both copies share
`%APPDATA%\Deskbar`, and `state.json` records which version saved it. The Store runs a few
days behind GitHub, and an older copy within the same major version loads a newer file. When it
saves, it keeps the top-level settings it does not know about; a setting a newer version added
inside a workspace, a rule or the bar's own settings is still dropped. A copy that finds a file saved by a
newer major version does not load it. It shows a dialog that tells you to start the newer copy,
or to remove it and delete the `WrittenBy` line from `state.json` to go on with the older one.

### Deskbar Pro

Deskbar is free for personal use, and nothing in it is locked. If you use it for work, please buy
Deskbar Pro: US$18.99 once, not a subscription (the Store sets the price in other currencies). It
is an add-on in the Microsoft Store copy and comes with priority support: a report sent with
**Report a problem…** from a copy with Pro is marked priority, and those are answered first. Pro
belongs to your Microsoft account, so it follows you to any PC where you run the Store copy signed
in with that account.

A copy without Pro asks, gently. After two weeks and about 20 hours of active use, a line at the
bottom of the bar says that Deskbar is free for personal use and what Pro costs.
**Get Pro** buys it through the Store, and **Not now** hides the line until the next day. Once
Pro is bought, the line does not come back.

In the GitHub copy, **Get Pro** explains that Pro is bought in the Store copy and opens Deskbar's
Store page. Install the Store copy and your workspaces and settings come along, because both copies
use `%APPDATA%\Deskbar`.

### "Windows protected your PC"

The executable is **not code-signed yet**, so SmartScreen warns the first time you run it. Click
**More info → Run anyway**. If that is not acceptable in your environment, build it from source
instead:

```powershell
git clone https://github.com/AppifySheets/Deskbar.git
cd Deskbar
dotnet publish src/Deskbar.App/Deskbar.App.csproj -c Release -r win-x64 `
  --self-contained true -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
  -o artifacts/publish
```

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download). The result is a single exe
of roughly 75 MB in `artifacts/publish`. It is not trimmed, because WPF is not trim-safe.

## The bar

An always-on-top strip with one row per workspace. It is the surface you will live in, and the
only one that lists your windows.

### Reading it

Each row carries the workspace's name on a line of its own above the icons, left-aligned and cut
with an ellipsis when it does not fit. Every row has a colour rail; the current workspace's row is
tinted with its colour and ringed in a solid outline. The row you came from is ringed in dashes
and the one before that in dots, so the row that one tap of `Win+Ctrl+Tab` will take you to is
visible without pressing anything. Hovering a row rings it in amber, the same ring the chord uses
for the row it would land on.

**The current workspace's windows, with their titles, sit in a thin strip along the top of every
screen**: each screen's strip holds that screen's windows of the workspace you are in, and
maximized windows stop below it. The active window's title is white, the rest are dimmer, and
pinned windows carry a pin glyph. The **Window list** submenu, on any row's menu and on the bar's
background menu, picks where the list goes: **At the top of each screen** (the default), **In the
workspace's row**, where the current workspace's row expands into one window per line, or **At the
bottom of the bar**, where it sits in a strip under the rows and the rows stay uniform. In the bar,
titles are cut to fit; widen the bar to see more of them.

<table align="center">
  <tr>
    <td align="center"><img src="docs/images/list-expanded.png" alt="The current workspace's row expanded in place into a list of its windows, one per line with icon and title, the other rows unchanged below it." /></td>
    <td align="center"><img src="docs/images/list-bottom.png" alt="The same bar with the current workspace's row at normal height and its window list in a strip under the last row instead." /></td>
  </tr>
  <tr>
    <td align="center"><em>Expand the current workspace</em></td>
    <td align="center"><em>Window list at the bottom of the bar</em></td>
  </tr>
</table>

<p align="center">
  <img src="docs/images/hover-card.png" alt="The pointer resting on a Notepad icon in the HRIS row, which is ringed in amber. Beside the bar a card reads Untitled - Notepad, then Notepad, HRIS, last used 5 h ago, above a quarter-size picture of the empty Notepad window, which lives on another desktop." />
</p>

More in [The bar](docs/features/the-bar.md), and on the window list, pinned workspaces and the previous
workspace's item in [Strips and pinned workspaces](docs/features/strips.md).

### Screens

With more than one monitor, each row is divided into one lane per screen, in the order your
screens physically sit (left to right, then down to the next row of them), not in whatever order
Windows numbered them. The first screen's icons start at the left edge; later screens' icons are
pushed to the right, and the second screen's lane is shaded a little darker than the row, so free
space collects in the middle of the row where a click switches workspace. Every row splits at the
same place, so a position on the bar always means "which screen".

The shaded lane is also a **drop target**: drag an icon into the other screen's lane on its own
row and the window moves to that screen, sized proportionally the way `Win+Shift+Arrow` does and
never shrunk. Drop it into the other lane on another workspace's row and it changes workspace and
screen in one gesture. A minimised window moved this way stays minimised and comes up on the new
screen when you next open it. During any drag, a small readout beside the bar says what dropping
here would do: "move to Work, screen 2".

### Clicking, dragging, moving

- **Click an icon** to jump to that window wherever it lives. Click it again, once you are in
  it, to minimise it.
- **Click anywhere else on a row**, the gaps between icons included, to switch to that workspace.
- **Drag an icon to another row** to move the window there. Dragging a background window leaves
  you where you are; dragging the window you are in takes you with it, because sending away the
  thing you are using and staying behind is never what you meant.
- **Drag a window by its own title bar onto a row** and it moves there too, back to its original
  place and size (still maximised if it was). You stay put. Windows' Snap preview may flash while
  you drag; ignore it.
- **Drag either side edge to set the bar's width.** Icons re-wrap as you drag and the width is
  remembered. A busy row wraps onto another line rather than making the whole bar wider.
- **`Ctrl`+drag or middle-drag moves the bar**, from anywhere on it. Drop it within an icon's
  width of a screen edge and it snaps flush. It remembers a position for each monitor arrangement,
  the way Windows 11 does for windows.
- The bar grows and shrinks at its bottom edge; its top stays where you put it.
- **Give a screen or a window a workspace of its own.** The small arrow right after a strip's
  workspace name moves every window of that workspace on that screen to a new workspace, and
  takes you there; the other screens are empty in it, and each window keeps its place and size.
  Hover a window's tab on a strip for the same arrow at its right edge, or right-click any
  window's icon and pick **Break out to a new workspace**, to do it for that one window. The new
  workspace goes right below the one you were in and is named after the window in front, so a VS
  Code window named by its folder gives the folder's name. It takes the settings of the workspace
  the windows came from: tiled or not, and its folder. Until you rename it, it is a
  throwaway: once its last window closes, or you move that window somewhere else, the workspace
  goes too and you land back where you were. Rename it from its row to keep it.
- **Right-click an icon** for the renaming items (below). **Right-click a row** for everything
  about that workspace. **Right-click empty bar** for the app-wide items: New workspace, docking,
  the Window list submenu, Minimize bar, Settings, Check for updates, any waiting update, and Exit.

<p align="center">
  <img src="docs/images/menu-background.png" alt="The menu from right-clicking empty bar: New workspace, Window list at the bottom of the bar, Undock from screen edge, Dock across both screens, Minimize bar, Settings, Check for updates, Exit." />
</p>

The bar does not appear in `Alt+Tab` or on the taskbar. It stays bright while you hold the chord,
drag an icon or have one of its menus open; otherwise it holds full strength for ten seconds after
the pointer leaves and then dims over four seconds to 35%. All four of those numbers are sliders
on Settings' The bar page. A fully opaque setting means it never dims.

### The workspace row menu

Right-click a row for: **Rename…**; **Insert before…** and **Insert after…**, which ask for the new
workspace's name and folder like **New workspace…** (see [Claude sessions](docs/features/claude-sessions.md#a-workspaces-folder));
**Open all bookmarks** (only when the workspace has bookmarks) and **Bookmark link from clipboard**;
the group items (next section); **Fold row**, which flips to **Unfold row**; **Pin to strip**, which
flips to **Unpin from strip**; the **Window list** submenu; the colour strip; **Delete workspace…**; and the bar items,
**Arrange workspaces**, where you drag rows to reorder or group them (it reads **Done arranging** while the mode is on), **Dock to screen edge**,
**Dock across both screens** and **Minimize bar**.

<p align="center">
  <img src="docs/images/menu-row.png" alt="The row menu beside the bar: Rename, Insert before, Insert after, New group, Move into group, Minimize row, Window list at the bottom of the bar, a strip of nine colour swatches, Custom, Transparent, By position, Move up, Move down, Move to top, Move to end, Delete workspace, Undock from screen edge, Dock across both screens, Minimize bar." />
</p>

**Fold row** draws the row as its name alone, for a workspace you are not working in right now. The
name is followed by how many windows it holds, and by the amber attention dot when one of them is
flashing for you, so folding never hides a message. Clicking the name still switches there, and a
window dropped on it still moves there. The workspace you are on always shows its icons, folded or
not; leave it and it folds again.

**Tile windows** lays the workspace's windows out on each screen while you are on it,
starting from a grid. Turn it on with the tile button at the top of the bar, beside Search, or from
the row's menu; the gap between tiles is set on Settings. Drop a tile on the edge of another to put it
above, below or beside that one, which takes half of its room and leaves the rest alone, so two
tiles can sit side by side over a third that spans the screen. Drop it close to the screen's own
edge and it gets that whole side. Dropping on the middle of a tile swaps the two. Drag a separation
between two tiles to resize them. Where two separations cross, the drag moves only the part beside
the tile you hold, so the tiles across the crossing keep their size. The layout you make is kept,
across restarts too. A new window fills an empty screen when there is one, and otherwise goes to the
screen of the window you used last, never to one you keep clear from its strip's menu (**Keep new windows off this screen**). Tick
**Split Code windows last** on a VS Code icon's menu and a new window leaves your three latest VS Code
windows alone while any other tile can give it room. `Win+Ctrl+Shift` with an arrow goes to the window on
that side, across screens too, and puts the mouse pointer in its middle.

More in [Tiling](docs/features/tiling.md).

**Colour.** Nine swatches sit in one strip inside the menu, with the current choice ringed. Below
them, **Custom…** opens Windows' own colour dialog starting on the row's current colour;
**Transparent** opts the row out of tinting; **By position** hands the colour back to the palette.
Palette colours follow *position*, so inserting a row above recolours the rows below it; picking a
colour pins it.

**Delete workspace…** asks first, and the dialog defaults to No. When the workspace still holds
windows it names the apps and closes them with it, the way their own close button would, nothing
killed; if an app refuses to close (an unsaved document, usually) nothing is deleted and it tells
you which one. The alternative, letting Windows delete the desktop, scatters those windows onto a
neighbouring desktop where you find them days later, so this app does not do that.

### Bookmarks

A workspace can keep bookmarks for the things you start there: a web link (an internal dashboard), a program
(a remote desktop tool) or an installed app (a PWA or a Store app). They show as chips after the row's
windows, behind a thin divider, drawn faded with a dashed outline. A link's icon carries a small dot, so it
reads apart from a program. Point at a chip and it comes to full strength; its tooltip gives the name and what
it opens. A folded row shows no chips, and a workspace with no windows shows only its chips.

There are three ways to add one:

- Drop a link, an `.exe`, a `.lnk` or a `.url` on the row. The readout says `→ bookmark in <workspace>` while
  the thing is over the row. A dragged address-bar link is named after the page title when the browser offers
  it, else after the site. An `.exe` is named after its file description. A Start menu shortcut of a Store app
  or an Edge PWA becomes an app bookmark; one of a site Chrome installed as an app becomes a program bookmark. Only the first file of a drop is taken.
- Right-click a window and pick **Bookmark in this workspace**. A PWA, a Store app or Windows Terminal
  gives an app bookmark, and an ordinary desktop program gives a program bookmark. That includes a site Chrome
  installed as an app, as long as it has a Start menu entry. A plain browser window,
  an Explorer or other shell window, an elevated window Deskbar cannot read, a Store app hosted by
  ApplicationFrameHost with no app id, and Deskbar's own windows get no item.
- Copy a link, right-click the row and pick **Bookmark link from clipboard**. The item is enabled only while
  the clipboard holds a web address.

Only `http` and `https` links are accepted, and adding the same thing twice is refused.

A click on a chip switches to its workspace and opens it there, so a link opens in a browser window on that
desktop and a program's window lands in that workspace. A link opens as a tab in the workspace's browser window
when it has one; when it has none, Deskbar opens a new window of your default browser and puts it in that
workspace, rather than leaving the link to a browser window on another desktop. Nothing opens on its own: switching to a workspace
starts none of its bookmarks. A program or app chip is hidden while it has a window open anywhere, and comes
back when the window closes. A program that lives only in the tray has no window, so its chip stays and a click
starts it. A link chip is never hidden, since Deskbar sees windows and not tabs. Once you open a link, its
chip turns bright with a solid outline while the browser window the link went into stays open, and goes back
to faded when that window closes. Closing only the tab does not count. A click on a bright link opens it again.
After a restart every link chip starts faded.

Right-click a chip for **Open**, **Open all bookmarks**, **Rename…**, **Colour** and **Remove**. **Open all
bookmarks** switches once and opens every chip that is showing, so a program already running is not started again.
**Colour** offers the same palette and **Custom…** as a workspace, plus **Default** to clear it. The colour goes
around the icon, never on it: the chip's outline turns that colour, a small bar appears under the icon, and an open
chip sits on a tint of it. Two chips in one row that show the same icon (two Portainer instances, say) get the
small coloured underline that repeated windows get, automatically, unless one has a colour of its own.

The workspace you are in also shows its chips on the screen strips, after the window tabs and just before the
pinned workspaces' items. They look and work the same as on the row.

Chips can be dragged like window icons:

- Drag a program or app chip into another screen's half of its own row and the bookmark remembers that screen.
  Its chip then sits in that screen's part of the row and only on that screen's strip, and opening it puts the new
  window on that screen. The readout says `→ put on screen 2`. If that screen is not connected, the chip goes back
  to the first part of the row and opens wherever the window would have opened.
- Drag any chip onto another workspace's row to move the bookmark there (`→ move to <workspace>`). It is refused if
  that workspace already has the same bookmark.
- A link has no screen, since it opens in a browser window Deskbar does not move, so dragging it within its own row
  only says so.

`deskbar.cmd bookmark` has the same commands (`list`, `add`, `rename`, `remove`, `open`, `open-all`, `move` and
`color`); `deskbar.cmd help` lists them. `bookmark move <workspace> <name> --screen 2`, `--any-screen` or
`--to <workspace>` is the drag, and `bookmark color <workspace> <name> #RRGGBB` (or `default`) is the colour.

A link chip shows the site's own icon. For each web-link bookmark Deskbar asks that site, once, for
`/favicon.ico`. When the site has none there, Deskbar reads the bookmarked page once and fetches the icon the page
names, but only from the same site (same scheme, host and port) and never an SVG. That is three requests at most,
none of them redirected, with no cookies or credentials. The icon is kept under `%APPDATA%\Deskbar\bookmark-icons`.
Until it arrives, or if the site has none, the chip shows a coloured tile with the first letter of its name. A
failed fetch is tried again at the next start. See [the privacy page](https://deskbar.app/privacy).

### Groups

Related workspaces can be grouped. A group has one caption, one colour settable from any of its
rows, and a line drawn down its left edge like a tree.

**New group…** on a row, or **Move into group** when groups already exist, makes a group: a name
and a box. Every group has a dim header row with its own menu (**Rename group…**, **Ungroup**,
**Fold group**, the colour strip, and **Move group up**, **Move group down**, **Move group to top**
and **Move group to end**, which move the whole group past the rows around it).

A row inside a group offers **Fold group '…'**, **Move out of group** and **Ungroup '…'**; the
last names the group because it affects rows other than the one you clicked.

**Fold group** draws the whole group as one line: its name, then each member's name, then how many
windows they hold between them and the attention dot if any of them wants you. Each name on the line
switches to that workspace. The workspace you are on keeps its full row under the line. A folded
group's line has the group's menu, which is where **Unfold group** is. Folding a group leaves each
member's own fold alone, so unfolding it puts every row back the way it was. Leaving a group of two dissolves it.
Ungrouping keeps every desktop, name and position.

### Arranging the bar

**Arrange workspaces**, on any row's menu, a group header's menu or the bar's own menu, lets you
reorder and group rows by dragging. `deskbar.cmd arrange on` and `arrange off` do the same from a
script. Neither works while the bar is minimized: restore it first. The pipe does not
bring the bar to the front, so `Esc` works only once the bar has focus. End the mode with `Esc`, with
**Done** on the strip at the bottom of the bar ("Drag rows to arrange · Esc"), or with **Done
arranging** on the menu.

More in [Arranging the bar](docs/features/arranging.md).

### Pinned, unnamed and unplaced rows

The **pinned row** sits at the top. Drop an icon on it to pin that window to every desktop so it
follows you everywhere; drag it off onto a workspace row to unpin it. Its caption line holds the
bar's header: **Start** and **Search** buttons on the left, and on the right **↩**, which goes
back to the workspace you were on before this one (the same thing one tap of `Win+Ctrl+Tab` does,
for when your hand is on the mouse), and a minimise button, which puts the bar away.

**Desktops you have not named** appear as their own rows below the workspaces, so nothing on your
machine is missing from the bar. Right-click one for **Name this desktop…**, which also renames it
in Task View so the two agree, or **New workspace…**.

An **Unplaced** row catches windows whose desktop Windows will not report, with a note saying why
each one could not be placed. Apps minimised to the tray do not fall into it; they keep their
workspace and reappear in it when reopened.

### Minimising the bar

**Minimize bar** is on every bar menu, on the tray menu, and behind the minimise button in the
bar's header. The bar goes
away and leaves a taskbar button that is pinned to every desktop; click it, or the tray item that
now reads **Show bar**, to bring the bar back. The X on that button's thumbnail restores the bar;
it does not exit. The state survives a restart.

### Docking

By default the bar floats wherever you drop it. Two other modes exist, both off by default and
both toggled from any bar menu, from the **Dock the bar to the edge of its screen** box in Settings,
or from the command line.

**Dock to screen edge** turns the bar into an app bar on the left or right edge of its screen,
full height with square corners. Windows reserves that strip: maximised windows, Snap and new
windows keep clear of it. The bar cannot be moved while docked (moving the strip would leave the
reservation behind), but its width can still be dragged. A full-screen window on its screen has the
bar step just behind it while it is in front. Minimising the bar gives the strip back.

<table align="center">
  <tr>
    <td align="center" valign="top"><img src="docs/images/bar-docked-edge.png" alt="The bar docked to the left edge of a screen: full height with square corners, the workspace rows at the top and the taskbar pieces at the foot of the screen, shown at about half size." /></td>
    <td align="center" valign="top"><img src="docs/images/bar-docked-across.png" alt="Two screen outlines side by side, the left one sitting 246 pixels lower than the right. The bar straddles the seam between them, one lane on each screen, with its rows starting at the height both screens share and the taskbar pieces at the bottom of the shorter overlap." /></td>
  </tr>
  <tr>
    <td align="center"><em>Docked to one screen's edge</em></td>
    <td align="center"><em>Docked across both screens, which are not level</em></td>
  </tr>
</table>

Compare the floating bar at the top of this page: the same rows, but only as tall as its content,
with rounded corners, wherever you dropped it.

More in [Docking and taskbar pieces](docs/features/docking.md).

### Taskbar pieces

Docked or not, the bar carries enough of the taskbar that you can leave Windows' own on auto-hide.

<table align="center">
  <tr>
    <td align="center" valign="bottom"><img src="docs/images/menu-volume.png" alt="The volume dial clicked: a menu listing Speakers and Headphones with the default ticked, then Mute, above the bottom strip with its tray chevron, wifi, volume dial, bell and clock." /></td>
    <td align="center" valign="bottom"><img src="docs/images/menu-pin.png" alt="A taskbar pin right-clicked: the app's name greyed out, then New window, Open file location and Unpin from taskbar, above the two lines of pins and the strip." /></td>
  </tr>
  <tr>
    <td align="center"><em>The volume dial's device menu</em></td>
    <td align="center"><em>A pin's menu</em></td>
  </tr>
</table>

More in [Docking and taskbar pieces](docs/features/docking.md).

## Switching workspaces

Hold `Win+Ctrl` and tap `Tab` to walk your workspaces in **most-recently-used** order; release to
switch. Add `Shift` to walk backwards. One tap therefore returns you to wherever you just were,
however your list is arranged, which is the whole reason `Alt+Tab` is worth using. `Esc` cancels.

While you hold the chord, a short list appears beside the bar showing the walk in order, and on
the bar itself the row you would land on is ringed in amber, with the window that would take
focus there outlined. Nothing switches until you let go, so walking past three workspaces does
not animate three desktop switches.

<p align="center">
  <img src="docs/images/switcher.png" alt="The chord held: a list beside the bar headed hold Win+Ctrl, tap Tab, with every workspace in most-recently-used order and its colour swatch, grouped ones shown as group then name, and the second entry highlighted. On the bar the matching row is ringed in amber and the window that would take focus there is outlined." />
</p>

More in [Switching workspaces](docs/features/switching.md).

## Quick find

`Win+Alt+Space`, or the bar's **Search** button, opens a search box over everything open on every
workspace: window titles, every browser tab and every VS Code editor tab (open Claude Code
sessions included, since each is a tab named after the session). Type a few letters of anything
in the title, in any order: `inv 10` finds "Invoice 2026-10". Results sit under the workspace they are in, in its colour, the workspaces you
used most recently first. Enter takes you there, Esc closes the box. A browser window is listed by
its tabs, so you find the page, not the window that happens to show it. A tab is found by its own
title or its workspace, so `code` does not list every tab of every VS Code window. Workspace
bookmarks are listed too, by name, program or site: Enter switches to the bookmark's workspace
and opens it there, as clicking its chip does.

More in [Quick find](docs/features/quick-find.md).

## Tasks

The bottom of the bar carries a short task list, for the things you want to remember while you work.
Type a note into the box at its top and press Enter (Shift+Enter starts a new line, which goes into
the note's description). Enter first opens the workspace menu under the box, with the keyboard on
the workspace you are on (or on the one picked by the chip under the box), so you see where the note
will land before it does: Enter again adds it there, the arrows or the first letters of another
workspace's name move to that one, and Esc goes back to the text without adding anything. Every workspace
menu of the task list opens with a Recent row on top: the workspaces your newest tasks went to, newest first, so
the few you use are a press or two away. They stay in their usual places below as well. Enter also hands the note to
Claude: it is added and Claude starts on it in the background, in the workspace's one folder or one you pick. Where Claude
has no folder to start in (a workspace with no repo, Claude sessions turned off, or Claude Code not installed), Enter only adds the note. To only
add it anywhere, press Ctrl+Enter instead (it asks for the workspace the same way): the new note is selected and glows
blue for a moment, so you can see where it landed. Two buttons after the workspace chip change what Enter does: with the
note on, Enter adds the task for you without Claude, as Ctrl+Enter does, and with the window button on, Enter adds it,
starts Claude and then opens the task in a window of its own, for a task you want to follow from its first message. When Claude starts, no
terminal or window opens, and the keyboard goes back to where you were typing: the task starts in the background. The
"running · pending" chip after the kind buttons counts every task Claude runs or is about to run, whoever it is assigned
to; click it for the list, pending first and the task you just started highlighted, and click a task to open it. The camera beside the flag toggles does the same with a picture of the window you were working in: the task gets the picture and the window's name, and Claude starts on it. Type `/` at the start of the box to pick one of the repo's own Claude Code
skills for that workspace, the ones its repos keep in `.claude/skills` (the list comes from Claude Code itself), and the session starts by running it. The microphone at the box's right end (or Ctrl+M) records a voice note and writes its words into the box, on this PC, in English or Georgian; the new-task window and the tasks panel's subtask and comment boxes have one too (see [Voice notes](docs/features/tasks.md#voice-notes)). A line on the bar has no tick box, so a long title
gets its whole second row; click a line to open its task in the tasks panel, and close it there or
with Close in the line's right-click menu, with six seconds to undo. In the tasks panel a line you close
keeps its place, struck through and with Undo, for as long as you keep working in the panel, so the lines
under it do not move up while you go down the list; it goes as soon as the pointer leaves the panel or you
switch to another tab (Needs you, Claude, Notes, All, Recent) or view, once you leave the panel alone for a minute or
so, or when you hide it.
An important task's title is bold and an urgent one's italic, which sorts the list into Covey's four
quadrants; set them from a line's right-click menu or the toggles in the tasks panel, and drag a line up
or down to reorder it. When there are more tasks than fit, the list scrolls with the mouse wheel.
Tasks waiting on you come first, but only three of them get a line (one on a floating bar): the rest fold into
one line, "+N more waiting on you", so your important tasks stay in sight right under it. Click that line to
open the tasks panel.
"+N more" (or "All tasks") opens the tasks panel,
with every task, its comments, and a Matrix view of the four quadrants side by side.
A task's open thread is never taller than the list less the task's own line, so the task stays in sight while you
read: the comments scroll inside the thread, starting at the latest, with its row of buttons above them and the
comment box below. Opening a thread scrolls the list just enough to show the line and the thread together.
In a comment box, "/" at the start lists the skills of the repo the task's session works in, and "@" anywhere lists
what a comment can mention: `@browser` and the session's subagents (`@agent-Explore`, `@agent-Plan` and the repo's
own). Up and Down pick, Tab or Enter fills it in. A comment with `@browser` restarts its session's idle background
process with Claude in Chrome turned on (`--chrome`), so Claude works in your own Chrome, signed in as you; a busy
session or one in a terminal can't be restarted from outside, so it uses its Playwright browser instead. A comment
with `@agent-<name>` asks the session to hand that part of the work to the subagent.
A command in a comment or a chat message copies with one click: point at anything in `backticks`, a code
block or words in double quotes, and "Click to copy" shows; a click puts the whole command on the clipboard, however
it wraps, and a small "Copied" note shows under the pointer for a moment.
A command a session asks you to run has a green **Run** button after it: a code block in a shell's language (`bash`,
`sh`, `pwsh`, `powershell` or `cmd`; a block with no language only copies, since that is how a draft or a sketch comes), a line that starts with `! ` (what you would type at Claude
Code's prompt), and `! ` in backticks. Other backticked text has **Run in a terminal** on its right-click, next to Copy.
The click opens a new terminal on the task's workspace, in the folder the task's session works in, and runs the command
there: a `! ` line in Git Bash, a block by its language, and PowerShell where Git
for Windows is not installed. Point at the button first to see the shell, the folder and the whole command; nothing
asks again. The window stays open on the output, and when the command ends Deskbar posts its output on the task as
your reply, in a code block with nothing added (the exit code too, when it failed), so the session gets it without you
copying anything.
Right-click a link anywhere in a task (a comment, a chat message, the description, the question or the status line)
for **Copy link**: a web link copies its address, a file link its path, and a task id's link the task's markdown
link, the same one **Copy link** on a task line gives.
Point at a web link in a task's chat, comments or description and **Open in a new workspace** shows just above it. A
click makes a workspace named after the task, right below the one you are in, moves the task's window there, takes you
along and opens the link in a new window of your default browser beside it. File links and links to tasks don't get it.
The panel is a full-height strip docked just inside the bar, on every virtual desktop, and it pushes
maximized windows aside as the bar does. A window that is not maximized but reaches under the panel when
it opens or grows is moved out from under it, keeping its size where there is room and narrowed where
there is not. Click the same button, or the x in the panel's toolbar, to close
it. A task's page in the Inbox has the same x at the end of its top row, right after the ..., so the panel closes
without going back to the list first. Drag its inner edge to change the width (460 to start, 360 at the least, half the screen at the most);
Deskbar remembers the width and whether the panel was open. A search box (Ctrl+F; Esc or its x clears it) finds
tasks by every word you type, in their titles; tick Text beside it to look in status lines, questions, descriptions
and comments too (Deskbar remembers the tick). Type a task's id, or a
pull request's number (`523`, `#523`, `PR 523`, `Deskbar #523` or its link), and it finds that task in every
section, closed ones included, along with the tasks the filters show whose text has it. A Claude session's `gh pr create` puts the new pull request on its task by itself, and the task
window lists them under "Pull requests". GitHub issues work the same way: a session's `gh issue create` puts the
issue on its task, and `deskbar.cmd task issue <url> --session <id>` (or `task issue <task id> <url>`) adds one
someone else filed; add `--filed` for one your side filed that never landed on its task, such as one filed
before your Deskbar recorded `gh issue create`, and the replies already on it reach the session. Deskbar then asks gh about each open issue once a minute, writes the other side's new comments
onto the task and wakes its session, so neither end needs a polling loop; your own comments wake nothing. Each
issue is a chip beside the pull requests on the task's page, and the task window lists them under "Issues". Pull
requests are watched the same way: until a task is done, a colleague's comment on its own pull request wakes the
session, and a pull request a session commented on (`gh pr comment`) is watched for the reply and listed under
"Pull requests" marked "(asked)". A reply there, or on a filed or picked-up issue, starts a new session when the
old one can't be resumed. Closing a task does not end this while the issue or pull request it picked up or filed is still
open on GitHub: a new comment there reopens the task and wakes its session, or puts it back in your backlog when it has
no session to wake. Only comments from the repository's owner, members and collaborators count; people
outside it and bots never wake a session. Tasks with a live Claude session sit in their
own "Claude working" group right under "Waiting on you": the ones whose session is working right now first, then
the idle ones, dimmer, under a dashed "idle" line. The "Claude | working | idle" switch next to the status chips
shows only the tasks with a live Claude session, only the working ones or only the idle ones, and stays on across
restarts, as "Current workspace" does. A chip or checkbox that is on is filled blue. The List is a grid: a header names the columns (Task,
Status, Sessions, Who, Age, Workspace), and dragging the line between two headers makes a column wider or
narrower, the title taking whatever is left; double-click that line to put the column back. Deskbar
remembers the widths. The buttons (the toggles, comments, Open Claude and the menu) sit together at the right
end of each line. Below 850 DIP wide the lines go slim, without the header: the title takes the whole line and the line's buttons sit at the end of its last
line, or under it when there is no room. The List and
Matrix switch appears from 780 DIP. A full-screen app makes the panel step back until you leave it.
Every task can have a GitHub issue of its own that Deskbar keeps: it opens the issue when the task works in a switched-on
repository, rewrites its title and body when the task changes, and closes it (completed for done, not planned for closed)
or reopens it with the task. By default that is every private repository of your own GitHub account; everything else is
off, organisations included, even ones you administer. An owner's switch covers that owner's private repositories; a
public repository is on only when you switch the repository itself on, and its issues then go to a private companion
repository named like it with "-tasks" on the end, which Deskbar creates when it is missing, so a task's notes never land
in public. Deskbar opens one issue a minute for the open tasks in the repositories that are on. Settings has a
"Task issues on GitHub" block with a three-state box per owner and per repository (on, off, or the default) and a note of
what each is in effect; `deskbar.cmd task-issues on|off|clear <owner or owner/repo>` and `task-issues list` do the same
from a script. A session's `task brief` text, its context and decisions, appears on the issue and on the task's page.
Switching a repository off stops further edits and deletes nothing.
Each of those issues carries a "Start a Deskbar task" button under its "Kept by Deskbar" line, and each pull request a
session records on its task starts with one.
Anyone with Deskbar who clicks it (the button lives on the thread, so a colleague sees it too) gets a task of their own for
that thread, in the workspace whose folder is a clone of the repository; the click asks the browser to open
`deskbar://new/<thread address>`, and the task is found if one already holds the thread, never made twice. A click
starts nothing and writes nothing to GitHub: the task waits on your board until you press Start, and only Start
claims the thread and starts a session. A thread that is not a plain GitHub issue or pull request address is refused with
a message, and so is anything on another host. On a pull request the button sits in the description behind a hidden
first line, so Deskbar adds it once, and only to a pull request your own `gh` login opened. Ahead of it goes the link
back to the task the pull request was recorded on, unless the description already links that task. Next to it
sits a link to the task's issue when that issue lives in the pull request's own repository (never one in a private
companion, so a public pull request does not show the companion's name). A session that rewrites its pull request's
description with `gh pr edit` gets the button put back; a pull request recorded before this release gets it the next
time its session edits it. `deskbar.cmd task new-from <url>` does what the click does. A
session that picked up a colleague's task issue is told to ask there, as a comment whose last line is
`<!-- deskbar:executor -->`, which wakes the owner's session.
A script can add and change tasks with `deskbar.cmd task`, and every Claude Code session keeps a task of
its own here: it joins the task its work continues or creates one, keeps a short status line on it, asks
you through it (the task waits on you, in orange, with the question, and the pull request or page it wants you to
open is a link you click right there in the tasks panel, which takes you to the task's workspace and opens it there; a question it puts to you in Claude Code's own
multiple-choice dialog waits on you the same way, until you answer it in the terminal) and marks it done when it has
finished: a done task gets a green tick (a hollow green ring while what it merged is not running yet, filling in once it is: for a change to Deskbar, once the copy you are running holds it; for a change to any other app, once the session reports the version it saw running in that app's logs or health page with `task deployed`, or you pick "Mark deployed" on the task's menu; while Deskbar is still asking GitHub, in the minute after a task turns Done, it shows the ring too, never the full tick; only when GitHub cannot be asked at all, say with no `gh` or offline, does a done task keep the full tick; under the questions, the done tasks with a full tick come first and the hollow rings after them; a task not done yet shows the same ring once its change merges and the full tick once it runs, and loses that tick once you write on it after the deploy (a next change, or "it does not work"), until the next change runs too or the task is done), and every line in the tasks panel shows its status (a slim line in its tooltip). Only you close a task. Double-click a Claude task to go to its session, and pick "Start Claude
on this" on a note's menu to hand it to a new Claude session.

The panel works from the keyboard alone. Up and Down (Home, End) walk the lines, Enter opens the selected task's
page in the Inbox (its thread in the List), and Esc goes back. Left and Right switch the Inbox's tabs, and Ctrl+1 to
Ctrl+4 switch between Inbox, List, Matrix and Stats. The menu key or Shift+F10 opens the task's ... menu, then the
arrows walk it. C goes to the comment box, P opens the task's pull request, W moves it to another workspace, R
rechecks its state, N puts the keyboard in the bar's add box and Shift+N opens a window for writing a new task. A page
opens with the keyboard in its comment box, so there the letters are Alt+P, Alt+W, Alt+R and Alt+N, and Page Up and Page
Down scroll the page. Press ? or F1, or click "? keys" at the
panel's foot, for a card listing the keys of the view you are in.

In the tasks panel the menu's actions are also small buttons on the line itself, before its "⋯": Edit, Open in
window, Add subtask, Assign to, Related to, Move to and Delete, as many as the panel's width has room for. Before
them every open task's line has one Claude button, a small spark: orange on a task that has a Claude session
it can open, where it opens that session, and plain on a task that has none, where it starts Claude on it. A
task whose session cannot come back, because its worktree folder was removed after the work merged or its
transcript is gone, counts as having none: its spark is plain and starts a fresh session. "⋯" still has
them all.

A task can have subtasks, one level deep. Pick "Add subtask…" on a task's menu or its "+" button on the line, or
"Add subtask" in the row of buttons at the top of its open thread in the tasks panel when the line has no room for
it, and type a title in the box that opens right under it: that is all the brief it needs.
Enter opens the new subtask in the same place. A Claude session that takes up a subtask is told about its parent and the other subtasks,
with their status lines, your descriptions and comments, and every Claude session on them with the file its
conversation is kept in, so it reads what the earlier work found instead of you explaining it again. A subtask is
drawn right under its parent, starting with "↳", and a parent's line counts its open subtasks; opening a parent in
the tasks panel lists the ones without a line of their own (folded away, or hidden by a filter) as full lines, with
every button a task's line has; click one to open it right there, inside the parent's thread. Going the other way, an open subtask's thread starts with "↑ Subtask of" and its
parent's title, which you can click to show the parent (on the subtask's page in the Inbox the parent sits in a band above the title instead, where it never scrolls away), and "Open parent" on a subtask's menu (in the panel or on the
bar) does the same; a subtask's own window has a Parent button that opens the parent's window. Untick "Subtasks" at the top of the tasks panel to fold them into their parent's
line, in the panel and on the bar, which keeps the count; a subtask waiting on you stays in view. Drag a task onto the middle of another to put it
under that task; drop a subtask anywhere else, between two lines, to make it a plain task again. That holds for a subtask on a line of its own too (its parent snoozed or Claude's, or the subtask waiting on you); dropped back on its own line it stays as it is. In the tasks panel that works from the parent's open thread too: with Subtasks unticked a subtask is only listed there, and its entry drags out the same way. A parent closes last: while
any of its subtasks is still unfinished its tick will not close it, and its tooltip says how many are left. Subtasks that are done close with the parent, so a finished family closes with one tick on the parent, and Undo brings them all back. Claude finishes a parent
last too: its session cannot mark it done while a subtask is still being worked on or waits on you, its status line
says "Waits for its subtasks to finish" instead, and once the last subtask is done or closed Deskbar wakes the parent's
session to look over the whole piece of work and finish it. A repeating subtask is not waited for: it never finishes,
and goes on running on its own schedule after its parent is done.

A long task reads better in a window of its own. Pick "Open in window" on a task's menu (in the tasks panel or on
the bar), or the button at the top of its open thread, and the task opens in an ordinary window you can resize,
maximize and Alt+Tab to: the whole description with its links and pictures, the question or status line in full,
every comment with none cut short, its Claude sessions, its subtasks and its details. Edit (or F2) turns the title and
description into large boxes, with a Preview tab for the markdown; Ctrl+S or Ctrl+Enter saves and Esc cancels. Ctrl+Enter
posts a comment. Each task has one window, which opens on the task's own workspace and takes you there (a task on no workspace
opens on the desktop you are on), and every task window opens where you
last left one, at the size you gave it. Task windows still open when Deskbar closes come back when it starts again,
each where you left it and on the workspace it was on, without taking the keyboard. On a tiled workspace a task window takes a tile like any other app's window,
rather than floating over the grid. A task window whose task doesn't need you (Claude is working, or it is snoozed or done) parks after ten
untouched minutes in its group's Parked workspace, and comes back to its workspace when the task asks you something (see
[A task in its own window](docs/features/tasks.md#a-task-in-its-own-window)). Closing the task from its window ("Close task", or Close on its menu) closes the
window too; Undo stays on the task's line in the tasks panel and on the bar for a few seconds, but it brings back only
the task, not the window. A script opens one with `deskbar.cmd task open <id>`. To open every task this way
instead of as a page in the Inbox, tick "Open in windows" in the Inbox's Filter sheet (off until you tick it): a click
on an Inbox line or a bar line, the "Claude started" notice, a Stats line and "Open parent" then open the task's window.

To look at a task without touching the workspace you are on, pick "Open in a new workspace", right after "Open in
window" on a task's menu (panel and bar), on its line and in its page's header. The task's window goes to a new
workspace right below the one you are on, named after the task, with that workspace's tiling and folder, and you go
with it; the workspace you left keeps every window and tile. The new workspace joins your workspace's group, and when
your workspace is in no group, a group named after it is made for the two. The new workspace is a throwaway: close the
task's window and it goes, and a group made only for it goes too. Rename it to keep it. A script does the same with
`deskbar.cmd task open <id> --new-workspace`.

When one task's windows crowd a workspace, pick "Own workspace" on the task's menu (panel and bar). A workspace named
after the task is made right below the task's workspace, in its group, and the task's own windows move there: its
window, the VS Code window of its Claude session's worktree, and the windows its session moved there for you. You go
with them. While it lasts, the task's window opens there and its session's moves to the task's workspace land there.
When you close the task, its windows go back to the task's workspace and the workspace goes. Once a task has three
windows of its own, its bar line offers one: "3 windows · own workspace". Click it, or click its x and that task is
not offered one again. A script does the same with `deskbar.cmd task own-workspace <id>`.

"Copy link" on a task's menu copies a link to the task, ready to paste into a pull request, an issue or a message.
Clicked, it opens the task in its own window on the PC where Deskbar runs; the link goes through deskbar.app, which
hands it to Deskbar, so the browser asks once whether to open Deskbar. Claude sessions put their task's link at the top
of every pull request, issue, mockup and page they make for it. A script gets the link with `deskbar.cmd task link <id>`.

Tasks can be linked. "Duplicate of…" on a task's menu in the tasks panel closes it as a duplicate of another task
you pick by typing part of its title. The closed list and the duplicate's page header say "Duplicate of" that task, and
the header's title opens it. Both chats get a line at the moment of the close, "Closed as a duplicate of ..." on one and
"... was folded into this task" on the other, each naming the other task as a link; the lines stay if the duplicate is
reopened later, which drops the link itself. "Related to…" links two
tasks, and both threads list the link. A note a Claude session leaves for later is linked to the session's task
the same way, so you can tell what it follows up. A Claude session looks for the same or related work before it starts, reads
what the linked tasks' sessions did, and closes its own task as a duplicate when the work is already done elsewhere.
A task you add with no session on it is sorted by itself: one quick Claude call compares it with the open tasks of its
workspace, and Deskbar closes it as a duplicate, makes it a subtask or links it as related when one fits, with a line in
both chats saying why. Undo it as any link. The manager hears what the triage did on its next wake. A task you add and
start at once, here or on another PC, is compared the same way once its session is on it; then the answer goes to that
session as a suggestion, and the session decides whether to close its task as a duplicate.

One task's work can fix another. "Fixed by…" on a task's menu picks the task whose work fixed it, with the same
picker. The fixed task's page then shows a green **Fixed by** band above its title, and the fixing task's page a
**Fixes** block listing every task it fixes with its status; each opens the other task, and both chats get a line when
the link is made. When the fixing task is reported deployed, each task it fixes gets the same deploy evidence and
closes, with a line saying so. One that still asks you something, has a pull request of its own not yet deployed, or
has Claude working on it stays open, and its chat says why. A Claude session makes the link with `deskbar.cmd task
fixes <id> --session <session>` from the fixing side or `task fixed-by <id> --session <session>` from the fixed one,
and Deskbar makes it by itself when a merged pull request's body lists a task on a line that starts with Fixes, Closes
or Resolves (or in a list under a "Fixes:" line), with the task's deskbar.app link. A task merely mentioned in the body
is not touched. By hand: `deskbar.cmd task fixed-by <id> <by-id>`, and `task unfix <id>` or the cross on the "Fixed
by" line in the thread removes it.

A task whose work turns out to be another workspace's moves there by itself, once. Deskbar looks at where the task's
pull requests' repositories are worked on: a workspace whose folder is a checkout of that repository, or else the
workspace most of the repository's other tasks sit in. When they all point to one group of workspaces that is not the
task's own, Deskbar moves the task and a line in its chat says from where and why, with **Move back to …** and **Keep it
here** under it. A task with no pull requests is moved only when its related tasks and its session's folder agree on
another group. Deskbar never moves a task between workspaces of the same group. The move changes nothing else about the
task and wakes no session, and a task you move back stays where you put it.

A task you cannot do anything about yet can be snoozed. In the tasks panel, the moon beside a line's two toggles
(or "Snooze" on its menu) hides it for 1 hour, 3 hours, until 09:00 tomorrow or until 09:00 next Monday. A snoozed
task leaves the bar and the panel's lists and waits under the panel's "Snoozed" chip, which says when each one
comes back. It comes back by itself when the time is up, or sooner if its Claude session asks you something,
finishes, or its status changes, and "Wake now" brings it back at once. A task waiting on you can be snoozed too:
it leaves "Waiting on you" and comes back still waiting, with its question, unless the session asks something new
first, which brings it back at once. A script does the same with `deskbar.cmd task snooze <id> 2h` (or `tomorrow`, `monday`, `45m`, `3d`) and
`task wake <id>`.

The opposite of a snooze is a pin. "Pin to top" on a task's menu in the tasks panel keeps it under a "Pinned" caption at
the top of the Inbox, on every tab, with its usual state mark, until "Unpin" on the same menu puts it back. Every one of its
subtasks is drawn under it, working, waiting or not, and none folds away while the Subtasks box is unticked. The tab counts
still count each of them only in its own tab, and under a workspace or a group the panel shows only that place's pinned tasks. A script does the same with
`deskbar.cmd task pin <id>` and `task unpin <id>`.

A task can be made a priority. Tick "Priority" at the top of its page (or "Make priority" on its line's "⋯" menu in the
tasks panel, "Priority" on the bar's), and its session no longer waits its turn: it starts, resumes and is woken past the start
queue, the machine-busy hold and the usage reserve. It still stops for your own hold, for Claude's own limit, for a
lost login, and in the last 5% of either usage window, which stays yours. A small orange arrow marks its line. The tick
lasts until you clear it or close the task, and a priority task still counts as running, so the others wait a little
longer for a slot. A session sets it only when you tell it to, with `deskbar.cmd task priority <id> on` (`off` clears it);
`task list` shows `priority`.

A task can be evergreen: a standing task you keep sending work to and that is never finished, like an hourly round.
Tick "Evergreen" at the top of its page, beside "Priority" (or "Make evergreen" on its line's "⋯" menu in the tasks
panel, "Evergreen" on the bar's). Its session's `task done` is refused, so it sets its status line and rests in progress
until your next message, and Deskbar does not ask after it while it is quiet. Done is left out of its Status menu, and it
has no tick, no "Close task" button and no "Close when finished". It is never "Finished. Waits for its open subtask", and
as a subtask it never holds its parent's done. Close it from its "⋯" menu once it is over. A Done task you mark evergreen
goes back in progress. A session sets it with `deskbar.cmd task evergreen <id> on` (`off` clears it) when you ask, or when
it sees its own task is a standing one; `task list` shows `evergreen`.

A task can repeat. In the tasks panel, "Repeat" on a line's "⋯" menu (the task window's "⋯" menu has it too) offers
"Every hour", "Every hour, 09:00-19:00", "Every day at 09:00", "Every weekday at 09:00", "Every Monday at 09:00",
"Custom…" and "Off". Pick one and the task is given to Claude: at each time a background Claude session starts on it,
works, comments and calls it done, and the task goes quiet until the next time. A line that repeats carries a small
repeat mark; hover it to read the schedule, when the next run is and which model runs it (Sonnet unless you choose
another). A run never opens a window or takes focus, and a run that comes due while the last one is still going is
skipped. Nothing catches up after sleep or shutdown. Between runs the task waits under the "Snoozed" chip, and "Wake now"
starts a run at once. A comment you post between runs starts a fresh run that reads it, once the last run's session has
been stopped (about a minute after it goes idle); before that, the comment goes to that session. See
[Recurring tasks](docs/features/tasks.md#recurring-tasks).

The panel's Stats switch, next to List and Matrix, shows how the work is going: how many tasks are open,
how many were added and finished in the last 7 days, and the median time from added to finished. Under
the numbers are two charts covering up to two weeks. One shows the tasks still open at the end of each
day, which is what a burndown would draw. The other shows the tasks added and finished each day. Click a
day to list what was finished and added on it. Click a task in that list to go straight to it in the
panel, closed tasks included. "Finished" means Done or closed. Stats counts every task, whatever the
filters say. A script gets the same numbers as JSON with `deskbar.cmd task stats` (`--days 30` for a
longer stretch), and `deskbar.cmd tasks-window stats` opens the panel on Stats. Stats also shows what Claude spent
in the last 7 days, and lists the 8 tasks that cost the most in those days, closed ones included, each with its
dollars; click one to go to it.

Deskbar also counts what each task cost in Claude tokens. Every five minutes it reads the transcripts of the task's sessions
and keeps the totals on the task. A session's calls count for the task it joined last, its subagents' calls included.
The task window shows the total as a chip, like "$14.20 · 3.1M tokens". Hover it for the split: context loaded into
the cache, context read back from it, what Claude wrote, the largest context and the dollars per model. Dollars are
what the tokens would cost at Anthropic's API list prices. A subscription is not billed that way, but the figure is the
best measure of what uses up the plan's limits. Claude Code deletes transcripts after 30 days, and the totals kept on
the task stay after that, so a recorded cost never goes down. A task closed before this existed is counted once, as
long as its transcripts are still there. For your own analysis, `deskbar.cmd task cost <id>` prints one task's cost
with the split by model and by day, and `deskbar.cmd task costs --csv` prints one line per costed task, costliest first,
for a spreadsheet (without `--csv` the same rows come as JSON).

The List's full line has a Cost column with the same dollars; hover a figure for the split. Click the Cost header to
sort each group costliest first, again for cheapest first, and a third time to go back to your own order. The Age
header sorts the same way, oldest first and then newest first. The groups stay where they are and a subtask stays under
its parent; only the lines inside each group move, and tasks with no cost yet go last. While a sort is on, lines
cannot be dragged, because a dropped line would not stay where you put it. The Inbox has a Sort button next to Filter
with the same choices: longest in its state first, most recent first, or costliest first, inside each caption. Each
Inbox line shows its cost under its time. The List and the Inbox share one sort, and `deskbar.cmd tasks-window sort
costliest` (or `own`, `longest`, `recent`, `cheapest`) sets it from a script.

To see what used up the current five-hour limit window, `deskbar.cmd task costs --window` prints what each Claude
session spent since the window began, costliest first, with the task it worked on. Sessions on no task count too, such
as the manager and your own. `deskbar.cmd task costs --since 13:18` does the same from a time of your choosing (also
`--since 2h`, or a date and time). The window's start comes from the last usage reading; when that reading has reset,
Deskbar works the start out from the calls and says so. The figures come from the calls Deskbar reads every 30 seconds
while sessions run, which go back to the window's start (or an hour, in a window younger than that), so an earlier time is refused.

The Manager button on the bar opens one background Claude session a day, on the Fable model, that looks after the
whole board. It reads `deskbar.cmd task overview`, which prints the machine's load and the tasks held for it, then one
line per open task, and acts only through
`deskbar.cmd task` commands: it can comment on a task, which wakes an idle session, and it can pass your words to a
task that is waiting on you. When you tell it to, it closes tasks that are already done, but never a recurring one.
It cannot delete or finish a task, or close one that is not done, and only what you say after "The user
says:" counts as you. The next day a click ends yesterday's and starts a new one. Deskbar keeps the manager running so
it stays in the Claude app on your phone: when Claude Code stops it, Deskbar resumes it, which spends no usage (Settings'
"Keep the manager running for the phone app").

The manager can also read without asking: any file (a session's transcript, the trace log, a repo's code) and the
`deskbar.cmd` commands that only report, such as `usage`, `usage log`, `usage-alarm`, `machine-busy status`,
`workspaces` and `windows`. So when you ask it why usage climbed or why a session waits, it answers from the figures,
not only from the board's status lines. Reading never makes the work its own: anything that needs fixing or a closer
look becomes a task with its own session, and the manager still has no way to edit files. A command that changes a
setting, such as `usage-pace off`, is not one of the reads.

Anything beyond those commands goes to Claude Code's auto mode, as long as "Answer Claude's permission questions in
Deskbar" is ticked and the tasks panel uses the Inbox view (otherwise it is refused, as before). Auto mode runs what its
checker judges safe and blocks the rest; the manager then tells you in a line what was blocked. After three blocks in a
row, auto mode pauses and asks you instead. The question shows as a card at the foot of the manager's panel, with the
same choices Claude Code's own dialog offers, and as the violet manager line on the bar ("Manager: Asks permission to
run: ..."), which opens the panel when clicked. The manager waits until you answer. Messages you send it meanwhile are
kept and reach it when its turn ends. A manager started before this change stays in manual mode, asking about every
such command, until the next day's manager, until you use Clear, or until you pick "Yes, and switch to auto mode" on
its card.

The manager opens in a panel of its own, docked just inside the tasks panel (just inside the bar while the tasks panel
is closed), so your tasks stay where they were. It lies over the windows on that side of the screen, which keep their
size. Tick "Make room" under its title to have the windows make room for it instead: maximized and new windows then keep
clear of the panel, and a window under it moves aside. Deskbar remembers the choice. It shows what the manager said and did as a chat, drawn like a task's
page, with a box at the foot that has the keyboard as soon as the panel opens. While the manager works, the line above
the box says so as it does on a task's page: what it is running, how long the turn has taken, and its to-do list if it
made one. Type in the box and press Enter to send it
a message (Shift+Enter starts a new line). With no manager running yet that day, your message starts one. If a task's
page is open in the Inbox as you send, your message names that task as "the current task". Drag the panel's inner edge
to make it wider or narrower; Deskbar remembers the width, and reopens the panel at the next start if you left it open.
The × at its top right closes it. The Claude button left of the box, the same one a task's page has there, closes the
panel and opens the manager's own Claude Code window in the same place.
`deskbar.cmd task show <id>` prints one task in full and `deskbar.cmd task manager` opens that terminal.

The panel shows one project's assistant at a time. To have several open, press **Undock** beside the ×: that assistant
moves to a window of its own, which you can resize, tile and put on any workspace, and the panel is free for the next
one. An undocked assistant opens in its own window from then on, where you last left it, and the windows you leave open
come back when Deskbar restarts. **Dock** in the window puts it back in the panel. `deskbar.cmd task manager undock
[project]` and `deskbar.cmd task manager dock [project]` do the same.

On a day you have opened it, Deskbar also wakes the manager when a Claude task is handed back to you because its
session stopped without asking or finishing. It is woken at most once every half hour, never in the middle of a turn,
and never for a question: every task's question is already on the bar. On a wake it nudges each stopped session once
with a comment. It does not repeat what the bar already shows, such as a task's question or a pull request to merge;
it tells you only what no single task shows, like two sessions doing the same work or one decision holding up several
tasks. A dot on the Manager button means a session stopped again after its nudge; opening the manager clears it.

Every three hours Deskbar also gives that day's manager a fresh look at the whole board. It clears the manager's
conversation, as the page's Clear does, and its first turn reads the board for stuck or silent sessions, sessions that
collide, and tasks that wait on another task's pull request without a link between them, which it links. Two tasks that
look like one job are put to you as one question; the sweep never closes a task. It waits while you are talking to the
manager (its question or unread answer is up, or you wrote to it in the last hour), while its window is open, while you
have been away from the computer for three hours or more, and while the usage pace holds Deskbar's own work.

Each sweep carries what Deskbar's task inspector finds wrong across the board, worked out without a model: a message held
for a slot for half an hour or more, a session busy in one turn for three hours with nothing said on its task, a task
whose pull requests merged two hours ago that was never marked done, and a red main that no task has taken on for half
an hour. It also looks at GitHub every half hour: an issue or pull request assigned to you that no task holds, one
whose task is closed, an issue labelled claude that nobody is assigned to in a repository the board works in but Team
intake does not cover, and a task picked up from an issue that has since closed. Every quarter of an hour it looks at the
GitHub Actions runs of the repositories a project's open tasks work in, for three things: jobs that waited four minutes or
more for a runner (three of them within two hours), a step that takes twice its usual time or longer, finished or still
running, and five or more runs of one workflow (and twice the usual number) under way at once on one branch. One of these wakes the project's assistant,
which files one task with the numbers and links to the runs, at most once a day for each kind and repository. The manager acts on each one. It sends held messages and reports a slot Deskbar failed to use, nudges stuck and
unfinished tasks, and files and starts a task for each red main. When something looks off between sweeps, the manager
page's **Inspect** button (`deskbar.cmd task manager inspect`) runs the inspector now and hands the findings to the
manager without clearing its conversation. A sweep repeats a problem only once a day; Inspect shows them all.

A reported deploy reaches the other sessions without the manager. When a session reports its change deployed (`task
deployed`, or you use Mark deployed), other tasks whose pull request in the same repository has merged but is not
reported deployed may be in that deploy as well. Deskbar writes a line in each one's thread and tells its Claude
session at once, and the session checks whether its own change runs and reports it itself.

Deskbar also watches the pull requests of tasks that have a Claude session, so the sessions need no watch loops of
their own. Once a minute it asks GitHub (through `gh`) about every pull request in flight, and tells the task's session
when the base branch moved, when the pull request conflicts, when it merged, and when the runs on its merge commit have
finished. A pull request merged into another feature branch has not shipped, so its task waits for the pull request that
takes that branch to the default one. Deskbar tells the manager only when a run on a merge commit failed. These nudges leave no line in the task's
thread. If `gh` is missing or signed out, Deskbar says so to the sessions after five minutes and they watch for
themselves again.

Your Claude can also take work from colleagues. Assign an issue or a pull request to your GitHub login and add the
label `claude`, and your Deskbar picks it up within a minute: it posts a comment on the thread that says whose Claude
took it, then wakes the task that already has the thread or makes a new one, and starts a capped session to answer. The
task goes to the workspace whose folder is a clone of that repository, and when this PC has no clone it waits on your
board for you. If you run Deskbar on two PCs with one login, the earliest claim comment wins and the other PC leaves
the thread alone. A bot's assignment is ignored. The session answers on the thread from the code and the history, and
asks you through the task before it changes code, pushes, closes or merges. In Settings, under Team intake, you can list
repositories (`deskbar.cmd intake add owner/repo`) whose open issues with the label `claude` and no assignee are taken
by whoever's Claude gets there first. To ask a colleague's Claude yourself, assign them the issue or pull request with
the label `claude`; your own sessions know how, and the reply wakes them.

Project assistants can message your Claude Duet chat when a task needs you. Give Deskbar the chat's address first: paste
its claude.ai link or session id under Claude Duet chat on Settings' Claude Code page, or run
`deskbar.cmd duet-chat <link or id>`. They use only that address and send Duet nothing until it is set.

When the manager needs a decision from you, its question shows as a violet line at the top of the bar's task list and
of the tasks panel, above every task's question. Click it to open the manager; your reply clears it.

When the manager answers a message of yours while neither its panel nor its window is in front, the same violet line
says "Manager answered" with the first line of the answer, in the bar's task list and at the top of the Inbox. Opening
the manager, bringing its window forward or writing to it again clears it. Its replies to Deskbar's own wakes leave no line.

"The current task", "this task" or "the open task" in a message to the manager means the task whose page is open in
the Inbox as you send it: Deskbar adds a line naming that task to your message. With the panel closed or showing a list,
no task is named, and the manager asks which one you mean.

The manager starts with Claude Code's Remote Control on, so it shows up as "Deskbar manager" in the Claude app on your
phone and you can talk to it from there, with the keyboard's microphone if you like. It is the only one: the sessions
Deskbar starts on tasks keep Remote Control off, whatever your Claude Code settings say, so the phone's list is not
buried under them. A session that already had Remote Control keeps it when it is resumed.

The manager's terminal window is docked the same way: it sits in a full-height column just inside the tasks panel (just inside the bar while
the panel is closed), and maximized and snapped windows keep clear of it, as they do of the panel. It is pinned to every
desktop, so it is there whichever workspace you are on. Drag its inner edge to make it wider or narrower; Deskbar
remembers the width. Dragged by its title bar, it goes back to its place. Closing it gives the space back. It carries
Claude's icon in violet instead of the plain one every task session has, a violet ring while it has focus, and its icon
glows while the manager's question waits on you.

The tasks screencast shows the old floating window and needs filming again for the panel.

More in [Tasks](docs/features/tasks.md).

## Goals

Weekly and monthly goals, after Covey's weekly planning: pick the few things that matter this week or
this month, and let the tasks serve them. A task can belong to a goal, from its "..." menu in the tasks
panel. The tasks panel can filter by goal, and a task's tooltip on the bar names its goal. For now
goals are added and changed with `deskbar.cmd goal`, and `goal list` shows how many of each goal's
tasks are done (a monthly goal also counts the weekly goals that belong to it). A planner window is
coming.

More in [Goals](docs/features/goals.md).

## Naming windows

Give a window a short name so the taskbar shows `RDP` instead of
`Remote Desktop Manager [server-01 - fhd]`. Right-click an icon on the bar for the renaming items.

<p align="center">
  <img src="docs/images/menu-icon.png" alt="The icon menu over a browser icon: Rename this window, Rename by title pattern, Rename all msedge windows, and a greyed-out Restore title." />
</p>

More in [Naming windows](docs/features/naming-windows.md).

## Where windows go

Deskbar never launches anything, and it moves or resizes a window on screen only when you ask:
by dropping it on another screen's lane, or by turning on [tiling](#the-workspace-row-menu) for a workspace.
The axis it arranges on its own is which desktop a window belongs to, and that it remembers.

More in [Where windows go](docs/features/where-windows-go.md).

## Settings

Left-click the tray icon. Settings lists its pages down the left and opens on **General**: General,
The bar, Windows and **Shortcuts**, then under Tasks the Claude Code, Usage, Servers, GitHub and
Voice notes pages, then **Time** and **Deskbar Pro**. Every setting applies as you change it.
Workspaces and rules are not managed here; the bar and its menus do that.

<p align="center">
  <img src="docs/images/manage-settings.png" alt="Settings on The bar page: the list of pages down the left (General, The bar, Windows, Shortcuts, then under Tasks Claude Code, Usage, GitHub and Voice notes, then Time and Deskbar Pro), and on the right the bar's three boxes, the bottom strip's items, the Dimming slider at 35 percent, the start of Before it starts dimming, Reset the bar's look to defaults, and a footer saying boxes and sliders apply at once." />
</p>
<p align="center">
  <img src="docs/images/manage-shortcuts.png" alt="Settings on the Shortcuts tab: a paragraph on global shortcuts being exclusive, the Switch workspaces section with the chord box reading Win+Ctrl+Tab, Apply and Reset to default, and the hint hold Win+Ctrl, tap Tab to walk forwards, add Shift to walk backwards." />
</p>

More in [Settings](docs/features/manage.md).

## Updates

Every five minutes Deskbar asks GitHub whether a newer release exists (a release whose exe is
still being built is ignored until it is ready). When one appears you are asked once, in a small
window of the app's own: "Update Deskbar to 1.28.0?". Say no and an **Update to …** item stays
on the tray and bar menus until you are on that version. Only the newest offer is ever shown.

More in [Updates](docs/features/updates.md).

## Reporting a problem

**Report a problem…** on the tray menu and the bar's menu opens a small window: say what happened,
paste screenshots with Ctrl+V (Win+Shift+S works well) or drop image files on it, up to five, and
press Send. Nobody needs an account or a sign-in. The manager session sends one for you when you
ask it to, and `deskbar.cmd report -` does it from a script. A Claude session that finds a bug in
Deskbar while working on one of your tasks reports it on its own, with no window and no debug dump,
and leaves the reference on the task as a folded line.

More in [Reporting a problem](docs/features/reporting-a-problem.md).

## Driving it from scripts

While Deskbar runs it keeps a small batch file at `%APPDATA%\Deskbar\deskbar.cmd` that
hands a command to the running copy. A coding agent that has just set up a git worktree can give
it a workspace of its own and move the editor there:

```powershell
& "$env:APPDATA\Deskbar\deskbar.cmd" move wt-login --create --group EC --title wt-login --wait 20
```

Everything the bar's menus do has a command, and each one runs the same code as its menu item.
`help` prints the list from the running copy, so it always matches the version you have.

More in [Driving it from scripts](docs/features/scripts.md), with the full list of commands.

### Claude Code

When Claude Code is installed (there is a `.claude` folder in your profile), Deskbar keeps a skill at
`%USERPROFILE%\.claude\skills\deskbar\SKILL.md`. Every Claude Code session on the machine then knows
to open links with `open`, start programs with `start` and move the windows it opens with
`move --no-follow`, so they land in the session's own workspace instead of on the one you are
looking at. The file is rewritten when Deskbar updates.

It also adds two hooks to `%USERPROFILE%\.claude\settings.json`, beside any you have: when a session
finishes a reply or waits for a permission while you are on another workspace, that workspace's name
and colour rail flash orange on the bar and the session's VS Code icon glows. When you go there, that
window's border blinks orange for five seconds, or until you click or type in it. The
hooks run `%APPDATA%\Deskbar\claude-hook.cmd`, which hands the hook's details to `deskbar.cmd claude-hook`
and always exits 0. When Deskbar is not running, the hook prints nothing and the session carries on.

With **Claude Code sessions keep their tasks in the task list** ticked under it (on by default), the Stop hook also
nudges a session whose turn ends with its task still in progress and nothing of its own running in the
background: once per reply, it tells the session to run `task ask` if the next move is yours, so the task
comes to you with a question instead of sitting out of sight. A reply that ends by asking you something while
its task has no open question gets its own nudge, even with background work running: put the question
through `task ask`, so it appears under Waiting on you, or stop quietly if it was not meant for you.
Where the session's comment waiter is running,
the nudge arrives through it and shows in the session as one line, "Deskbar", followed by the session's short
reply. Otherwise Claude Code holds the stop and shows the nudge in yellow under "Stop hook reported a problem".
That label is Claude Code's name for any Stop hook that keeps a turn going. Nothing has failed. Three more
hooks, on SessionStart, UserPromptSubmit and SessionEnd, run `claude-task-hook.cmd`. A starting session
is told its task, or the open tasks on its workspace it could join and how to create its own; each of
your messages reminds it of its task in one line. Your message changes no status: the session says when your
reply settled its question, and puts a done task back in progress only when your message gives it more work. Sessions run
with `claude -p` or the Agent SDK are left out. `deskbar.cmd claude-tasks off` turns this off.

While it is on, Deskbar also reads Claude Code's own list of running sessions (`claude agents --json`)
every 15 seconds. A session no task knows, still running after two minutes, gets a task of its own, on the
workspace of the VS Code window showing its folder (or, with no such window, where the latest task in its repo went), once its hooks have said someone is at it (so `claude -p`
runs stay off the board); if it later joins a task of its own, the one Deskbar made
goes away again unless you have changed it (renamed, moved, flagged, linked to a goal, set its status,
assigned it, described it or commented on it). When the session of an open task is no longer running, after a reboot, a crash or a
closed VS Code window, Deskbar resumes it in the background with `claude --bg --resume`, one session every
five seconds and never more than ten working at once (the rest wait their turn, tasks waiting on you and
important ones first; the minus and plus beside `3/10` on the bar's usage line, **Run at most ... task
sessions at once** on Settings, or `deskbar.cmd claude-max-sessions 10` change the number), and says so in the task's thread. The same limit holds
back a session Deskbar starts by itself (a recurring run, a subtask), whose status line says it waits to start,
and the messages Deskbar itself sends a session; what you click or write goes at once. A session Claude Code
brings back under a new id stays on its task. A session whose last turn was cut off is told to continue,
and one you stopped with Esc is not. Deskbar waits two minutes first: nothing is resumed in the first two
minutes after it starts, and a session must have been gone for two minutes, because VS Code brings its own
sessions back by itself after a restart or a window reload. After a reboot that means the sessions come back
two minutes after Deskbar next starts. A session you cleared with `/clear` is not resumed; the new one takes
its place on the task.
A big session that has been idle for longer than its prompt cache lives is compacted first, then resumed. Today
that is an hour; Deskbar reads it from the kind of cache the session's own calls wrote, so a change on Claude's side
is followed. Once the cache has expired, waking a session that holds 150K tokens or more would send its whole
conversation again at twice the input price. Deskbar runs `/compact` on Sonnet first, which costs a quarter of that or less, and the
thread says how far the conversation shrank. This applies to Opus and Fable sessions, where it saves the most, and
only to Deskbar's own resumes, not to a click or a comment you are waiting on.
A session whose turn died on your Claude usage limit is shown as stopped: its task's thread and status line say
so and name the time the limit resets. Deskbar resumes it a couple of minutes after that time and tells it to
continue, also when Claude Code still lists it, as long as it runs in the background. A Deskbar window open on
it closes with the restart and opens again on the woken session, so a restart waits while you are working in
that window. A session in a VS Code panel or a terminal cannot be restarted from
outside, so you type in it. A
comment on such a task reaches the session straight away, even before the limit resets. The same goes for a
session Claude Code still lists after its process has ended: a comment stops and resumes it with the comment,
instead of leaving it in an inbox nothing reads.
A session can also take your comment and then not act on it: Claude Code queues it and never starts a turn. Deskbar
checks that a turn starts within a minute of handing your comment over. If none does, the task's page says "Your comment
at 15:31 was not picked up" in place of "Claude is idle", and a background session is stopped and resumed with your
comment, so it answers once and not twice. A session in a VS Code panel or a terminal cannot be restarted from outside,
so the page and the thread ask you to type anything there to wake it. The line goes once the session takes a turn.
The reset time is only the latest the limit can last. If you lift it sooner (usage credits, for example), Deskbar
notices within five minutes: while a session is stopped on the limit, it asks Claude every five minutes with the
smallest request there is (a one-word Haiku reply that saves no session). On the first answer it resumes ONE
stopped session, and the others only once that one has had a real reply, so a wrong answer costs one refused
request and not a hundred. A refused request costs no usage, so the asking costs only that one answer, and
it stops as soon as no session is stopped on the limit. When another session of yours gets past the limit first,
Claude Code's own note in its transcript tells Deskbar sooner, once a reply follows the note; and any session
hitting the limit afterwards cancels the news. While a session is stopped on the limit Deskbar does not ask it
why its task has gone quiet, and keeps its own messages for it until it is resumed. A session that Claude Code warned about the limit and
that finished its turn and stopped by itself is woken too, with a message telling it to carry on, once the limit is
lifted or resets. One whose task waits on your answer is left for your answer. A resumed session is told that the
limit is over, and one that keeps waiting for the reset time although its own requests go through again is told to
carry on.
When Claude Code's login expires, every turn ends at once on "Login expired · Please run /login". Deskbar treats
such a session like one stopped on the usage limit: its task's status line says "Stopped: Claude login expired",
it gets no "has it gone quiet" question and no other message from Deskbar, and the bar's usage line turns into a
red "Claude login expired · run /login". Deskbar's own starts wait meanwhile, and their line says so; a start you
click goes. Run `/login` in any Claude window, or `claude /login` in a terminal. Deskbar's next usage reading (within
a few minutes) sees the login working, and every session that stopped on it is resumed as after a usage limit, a
few at a time, and told that the login works again. A session in a VS Code panel or a terminal cannot be restarted
from outside, so you type in it.
A session that keeps stopping straight after being woken, whose transcript Claude Code no longer keeps, or
whose resume fails (Claude's message goes into the thread), is left alone and its task waits on you with the
reason until you act on it: set its status and it tries again, or double-click it to bring the session back
and clear the give-up. Marking a task done lets its session go: once a done or closed task's background
session has sat idle for a minute, Deskbar stops it with `claude stop`, which keeps the conversation, and says so
in the thread. A session asking for your answer, any open task's session, a VS Code session and one you have
Deskbar's window open on all keep running. Double-click the task to bring the session back. When Claude Code's list cannot be read
(`claude` missing from the PATH, say), Settings says why under the resume box. **Resume the sessions of open
tasks after a restart or a crash**, under the tasks box, turns the resuming off and leaves the rest on
(`deskbar.cmd claude-resume off`). Claude Code keeps sessions for 30 days; raise `cleanupPeriodDays` in
`~/.claude/settings.json` to keep them longer.
When a session writes a plan with the superpowers writing-plans skill, it picks for itself how to build it,
Subagent-driven (a fresh helper and reviewer for each step) or Native (it builds the plan on its own), and says why in
one sentence, rather than asking you to choose. You still review the plan itself. Deskbar tells the session this when the
skill loads, through a hook on Claude Code's Skill tool. **Let sessions choose how to carry out a plan**, under the tasks
box and on by default, puts the question back (`deskbar.cmd claude-plan-choice off`).
By default every Claude Code session you sit at gets a task, including one you open yourself in VS Code or a terminal.
**Only sessions started from Deskbar get a task**, under the tasks box and off by default, leaves those out: a session you
start by hand is offered no task, is not adopted, and does not get a task line with each prompt, unless you tell it to
join one (a task it already has stays until you close it, and closing it does not bring it back when the window
reopens). Sessions Deskbar starts or wakes are unaffected, and the orange blink works as before
(`deskbar.cmd claude-own-sessions-only on`).
A faint line at the foot of the bar's task list (Inbox look) shows your Claude usage, as in
`5h 44% · 4h33m` and `week 7%` (how long until the five-hour window resets; the tooltip gives the reset and start times;
each figure turns bold yellow from 70% and red from 85%, and a coloured week adds its own time to reset, `week 78% · 2d4h`), from Claude's own meter for the account, so claude.ai and other computers
count too. Deskbar reads it with the same one-word Haiku request, once when it starts and then only while sessions
work or wait (every ten minutes, every three while work waits or the five-hour window is past 60%, and right after
a reset), never when nothing runs. `deskbar.cmd usage` prints the last reading. Between readings Deskbar also
works the figure out from what this computer's Claude sessions spent since (their transcripts, every 30 seconds while
one works), and `deskbar.cmd usage` prints that estimate too, with how fast the window is being spent. On each of those
sums a usage alarm checks six signs of a burst (fast burn, reload storm, runaway session, empty wakes, early limit,
spent elsewhere) and starts the investigator below when one trips; `deskbar.cmd usage-alarm` shows each sign's value
and threshold, `usage-alarm <sign> <value>|off|default` changes one, and `usage-alarm test <sign>` trips one by hand.
When reload storm or early limit trips, Deskbar also holds its own work: nothing of its own starts or resumes
(your starts, your comments and your clicks still do, and nothing running is stopped), the bar's usage line says "held"
with the reason in its tooltip, and the hold ends 30 minutes after the sign drops back, or now with
`deskbar.cmd usage-hold off`. `deskbar.cmd usage-hold` says whether it holds and why.
`deskbar.cmd usage log` prints the usage log: every reading, pace change, alarm trip, hold, task held back and let go,
held message, start anyway, keep-warm ping, compaction and wake, each with when and why (`--since 1d`, `--task <id>`,
`--kind hold`; kept 14 days). A task waiting under the hold names the sign, "usage held (reload-storm) until 20:36", and
the footer counts tasks started anyway apart, `8/6 +6 anyway`.
`deskbar.cmd usage investigate` adds a "Usage alarm" task with a digest of the window and starts a small,
read-only Sonnet session on it. It either marks the task done with what it found or asks you, with up to three
choices, and has the manager alert you (with no manager today, the task is marked urgent). Deskbar stops it once its
question is up, and your answer brings it back. One is open at a time, four a day at most
(`usage-investigations-per-day`, `usage-investigator-model`).
When memory runs out, Deskbar starts a second investigator the same way. Two things trip it: the two-minute memory
average going over the busy threshold (whether or not Deskbar holds its work for it), and Claude Code stopping a
session's command for low memory. CPU alone trips nothing. Deskbar adds a task with a snapshot of the programs holding
most, the largest processes and which Claude session and task started each, with the memory available, the free page list
and the commit charge against its limit, and starts a small Sonnet session on it with
no MCP servers of its own. It looks at logs and command lines for why (it may read any
file except `.env` files and Claude Code's credentials, and change none), and ends what a Claude session started and left
idle with `deskbar.cmd memory stop`. It refuses a process that has a window (or has one under it), a `claude.exe`
process, Deskbar itself, and one whose parent chain has no Claude session. Each stop is checked again just before it
runs, so it also refuses when something new started under the process, or a window opened, since the check. A server a
session restarts within 30 minutes is not stopped twice: the investigator asks you instead. Anything else, such as your
own app or a whole session, it asks you about with up to three choices and has the manager tell you. It may then
stop with `--approved` a pid named in the investigator's question that you replied to (on the task, or through the
manager); a window or a session is never stopped that way, so you close
those. One investigation is open at a time, with 30 minutes of quiet after it closes, and four a day at most
(`memory-investigations-per-day`). Past the four, a trip still writes its snapshot on a task but starts no session; at
0 a trip starts nothing at all. `memory investigate [<note>]` starts one by hand, skipping the cap and the quiet gap
(even at 0), and it counts toward the day's four for later trips, and `memory processes` prints the snapshot now
(`memory processes <pid>` shows one process with what started it and what runs under it, `memory processes <name>` every process of a program). Claude Code stops a command on Windows' low-memory
signal, which follows the free page list and can come with plenty of memory available, so Deskbar listens for that signal
and the snapshot says what memory was when the command was stopped. `memory-investigator-model` picks the
model. A new memory alarm closes the earlier memory alarms from the last two days that are still open (an old one often sits
on a question that has gone stale), with a Deskbar line on each saying which alarm took its place. It leaves a pinned
one, a snoozed one, one you have replied to and one with a pull request; the usage alarm is unchanged.

Deskbar paces its own work to that meter. **Pace sessions to the usage limit**, under the max sessions box in Settings
(on by default, `deskbar.cmd usage-pace on|off`), works out how many sessions the five-hour window can afford to keep
busy until it resets, and lets Deskbar's own resumes, starts and messages go only that many at a time, never more
than the max sessions box allows. Early in a window that is a few at a time, near its end more. The usage line then
reads `5h 44% · 4h33m · pace 3 of 5 · 4 wait`, and its tooltip says why and, when the window is being spent
too fast, when it would run out. A task waiting for that says "Waits to start: usage pace" or "Waits to resume: usage
pace". The last 15% of the five-hour window and 10% of the week are kept for you: once Deskbar's own work reaches
them it stops, and the manager is not woken for events either. That holds with pacing off too: off only drops the even
spread, so a pull request's "merged" or "runs finished" nudge, a deploy check or a queued start waits for the reset
like everything else of Deskbar's, and goes once usage is out of the reserve. The five-hour one shrinks over the last two hours
before the reset, down to 5% in the last hour, since what is left at the reset is lost anyway. That room is for
sessions whose cache is still warm: a session gone cold costs about a point to wake, so past the setting itself (85% by
default) Deskbar's own wakes of a cold session (a stalled task's ask, a watch nudge, a carry-on, a resume) wait for the
reset, and the usage log says so. Set them beside the pace box, or with
`deskbar.cmd usage-reserve <percent>` and `usage-reserve-week <percent>`. Your own clicks, comments, Reevaluate
presses and messages to the manager are never held, even inside the reserve. While no slot is free, a message Deskbar
writes to a session (a watch nudge, a deploy check, the manager's comment) waits in Deskbar and goes when one frees, a
`task go` or `task open-session` a session or the manager sends is refused with the reason, and a Claude task gone
quiet comes to you straight away instead of its session being asked about it. A running turn is never stopped.

Deskbar also holds its work while the computer itself is busy. **Hold Deskbar's work while the machine is busy**, under
the pace box (on by default, `deskbar.cmd machine-busy on|off`), watches the same CPU and memory readings as the bar's
stats line. When the CPU averages 80% or more over two minutes, or memory in use averages 90% or more, Deskbar's own
starts, resumes and messages wait. The usage line then reads `· machine busy`, and a waiting task says "Waits to start:
machine busy". Working background sessions get one message per busy spell: finish the step you are on, start no new
build, test run or subagent, end your turn and wait. Their tasks read "Waiting for the machine to calm down", and
keep-warm keeps their caches warm meanwhile. Once the CPU falls under 60% and memory under 85%, they are told to carry
on one at a time, so they do not all load the machine again at once: one every 15 seconds while the last few seconds'
load stays under those same lines, one a minute once it does not. Sessions you are typing in, and ones you woke
during the spell, are left alone. Set the thresholds and the window beside the box, or with `machine-busy-cpu`,
`machine-busy-memory` and `machine-busy-minutes`; `deskbar.cmd machine-busy status` shows the averages now, how
far the CPU fell after the last pause, and which tasks the hold is keeping back and how. `task overview` opens with
the same in two lines, so the Manager can tell you why a session waits.

The same list says whether each session is working or idle. When no session has worked on a Claude task
for 15 minutes, Deskbar first asks its session what the task is waiting on. If the next move is yours, the
session asks you, and the task shows under Waiting on you. If it is waiting on something else, like a CI run,
a background job or another session, it says so in its status line and the task stays with Claude. Each ask it
answers makes the next wait longer, up to four hours, until it works again. While it waits for a colleague to merge
its pull request, it can snooze its task instead: Deskbar still wakes it when the pull request merges. A session
watching something with its own background command is asked once, and not again while that command runs. A snoozed
task is not asked until 15 minutes after its snooze ends, and that ask says when the snooze ended. Only a
session that says nothing within 5 minutes, or one Deskbar cannot reach, has its task handed back to you. It
then shows on the bar with Claude's last status line, so a session that stopped with "ready to merge" without
asking you is not left out of sight. It goes back to Claude by itself once its session works on it again. A
task you assign to yourself stays yours.

Double-click a task, on the bar or in the tasks panel, to go to its session. You land on the task's
workspace, and a background session's Windows Terminal window comes to the front, or opens attached to it
(`claude attach`) when none is open; an ended session is resumed first. A VS Code session's window comes to
the front instead. "Open Claude", right after Edit on a Claude task's menu, does the same without the first
click, which would open the task in the tasks panel, and so does the Open Claude button on a Claude
task's line in the tasks panel. "Start Claude on this", in the same place on the menu of a task no session
has worked on and as a button in an open task's thread, starts a background session with the task as its
first message, in the task's folder or one you pick. It opens no terminal; "Open Claude" does that when you want one. A menu has one of the two,
never both: a task Claude already has gets "Open Claude", unless its session can no longer be opened (its
worktree folder is gone, or its transcript), and then it gets "Start Claude on this". An open thread follows
the same rule in its row of buttons: "Open Claude" while the task has a session to go to, which resumes an
ended one, and "Start Claude on this" only for a task without a session or one whose session has expired. For a fresh session beside an ended
one, use the start button in the task's own window ("Open in window"). A folder you pick from the start's list
or with "Choose a folder…" is marked trusted for Claude Code first, since picking it is your yes. When a folder is
still untrusted (a lone guess you never saw, or Claude Code has never run on this computer), Claude's message goes in the thread and Deskbar offers a terminal there for the trust
prompt, where the task's own session then starts on the task. A task's thread lists its sessions, newest first, as working, idle, ended or expired,
each but the expired ones with Open. `deskbar.cmd task go|start|open-session` do the same from a script.

Once you close a task, Deskbar cleans up after it. Each session works in its own git worktree under
`<repo>\.claude\worktrees\`, with its own build output, and those folders used to pile up until the drive was full.
Now Deskbar removes a closed task's worktree, its local branch and any test host or build process still running from
it. It does this right after you close the task, once the task's session has stopped, and every six hours for older
leftovers, including worktrees no task owns. It removes one only when all of these hold: every task that worked in it
is closed (a Done task keeps its worktree until you close it), no session is at it, nothing in it is uncommitted, and
its work is on the main branch. A program of yours running from it, such as a test build, also keeps it. The task gets
one line, "Removed its worktree x and branch x (3.1 GB)", when it was closed in the last week. Whatever Deskbar keeps
but cannot judge shows as one line in the manager's overview. `deskbar.cmd cleanup` starts a sweep now,
`deskbar.cmd cleanup --dry-run` starts one that only judges, `deskbar.cmd cleanup report` lists what the last one removed or
would remove and what it keeps and why, and
`deskbar.cmd worktree-cleanup off` turns the sweeps off.
When a Claude task looks stale, say it still asks you to merge a pull request you merged an hour ago, press
Reevaluate. The task's session wakes up (an idle or ended one too, the way a comment reaches it), checks where the
task really stands with gh and git, and follows it up. It looks at what is in each open pull request and does its
part: it rebases one that GitHub cannot rebase and merge by itself (one merely behind is left to the merge), fixes a failed check and answers review comments. Then it
puts right what is out of date: it settles a question that is already answered, marks finished work done and
rewrites an old status line. The button is the refresh icon right after the
orange Claude icon on a Claude task's line in the tasks panel, and "Reevaluate" is on the bar's right-click menu of a
Claude task. In the Inbox the state itself does it too: click the state mark at the left of a line, or the mark or
the state words ("Claude is idle") at the top of a task's page. A note's box and a finished task's tick still close
the task.
`deskbar.cmd task reevaluate <id>` does the same from a script.
Every session Deskbar starts on a task names its model, so it does not follow whatever model your Claude Code
settings hold that day: Opus until you choose another with `deskbar.cmd claude-model <name>` (an alias such as
`sonnet` or `fable`, or a model's full name; without a name it says what is set), and
`deskbar.cmd task start <id> --model <name>` picks one for a single session. A session keeps the model it
started with when it is resumed, and an alias follows Anthropic's releases: a session on `opus` wakes on the newest Opus. A
task's page names the model at the left under the comment box, and a click there, or `deskbar.cmd task model <id> <name>`,
changes it for that session. Every session Deskbar starts on a task also compacts its conversation once it
reaches 400K tokens rather than near the 1M models' full window. It used to be 200K, but measured against the
usage meter, re-reading a long conversation costs next to nothing toward your 5-hour limit while writing it to the
cache again after each compaction is what counts, so a busy session compacting every few minutes at 200K used more
than one that runs on. The manager compacts at 100K, since it reads the board afresh every turn. A session that
grows past its window pauses for about 20 seconds while it compacts.
Sessions you start yourself are not affected. The briefing each task session gets also tells it to hand test runs, searches
and rebases to a subagent on a cheaper model, and to have its strongest model review the diff before it opens
a pull request.
The window opens in Deskbar's own "Deskbar Claude" Windows Terminal profile (Dark Modern colours, Claude's
colours and bold text as Claude draws them, installed while the tasks box is ticked and removed when either
Claude box is unticked), and closing it leaves the
session running. On the bar the window carries Claude's icon, read from `claude.exe`, instead of the terminal's.
Where Windows Terminal is not installed, as on Windows Server 2022, these windows open as plain console
windows running `claude.exe`, with the same title, so they are found again the same way. This needs the Claude
Code CLI's `claude.exe`, which Deskbar finds on the PATH (as the
registry has it now, so an install made while Deskbar runs counts) or in the native installer's
`%USERPROFILE%\.local\bin`. An npm install alone is not enough, since it has no `claude.exe`. When "Start Claude on
this" finds no `claude.exe`, Deskbar offers to install Claude Code: Yes opens a terminal in the chosen folder that runs
Claude Code's official installer (`https://claude.ai/install.ps1`) and then the task's Claude session, so you sign in
and trust the folder there and it starts on the task. A start or a window that fails for any other reason says so
in a message box as well as in the thread.

The first time Deskbar changes `settings.json` it keeps the original as `settings.json.deskbar-backup`,
and it leaves a file with comments in it alone.

More in [Claude Code sessions](docs/features/claude-sessions.md).

## Why this matters

Switching between projects is expensive, and the expensive part is not the switch. It is
**rebuilding the context you had before**. Here is what the research says about that, including
the parts that argue against this app.

### The unit people think in is the project, not the window

[González and Mark](https://dl.acm.org/doi/10.1145/985692.985707) followed analysts, developers
and managers through their working days and found that people organise work into **"working
spheres"**: thematically connected units, each with its own documents, tools and people. Workers
spent roughly **three minutes on a single event** before switching, and a little over two minutes
on any one document or tool.

A taskbar shows you windows. Your head is organised by spheres. That mismatch is the gap. Mark's
later work found the fragmentation getting finer still: average time on a single screen fell from
about **2.5 minutes in 2004 to roughly 47 seconds**.

### Resuming is the costly half, and it is mostly searching

The most directly relevant study is
[Parnin and Rugaber's](https://link.springer.com/article/10.1007/s11219-010-9104-9) analysis of
**10,000 recorded programming sessions from 86 developers**, plus a survey of 414 more. Two numbers
stand out:

- only **10%** of sessions resume programming activity within a minute of an interruption;
- only **7%** involve *no* navigation to other locations before editing resumes.

After a switch, most of the time goes on re-finding things rather than doing the work. That is the
cost a workspace tool can attack.

### Your windows are external memory, not clutter

The same study names the strategy developers invent for themselves, **cue priming**: deliberately
leaving the last edited window open, or highlighting the relevant lines, so that returning to the
task triggers recall.

This is the crux of the argument. **A window arrangement is externalised mental state.** Every
open window is a deliberate cue about where you were. Anything that scatters the arrangement
destroys the cue, and anything that preserves it preserves the context for free. Deskbar does
not help you rebuild context; it stops the context being demolished.

Which is why, left to itself, it never changes a window's size or where it sits on screen, and it
opens nothing for you. It arranges your windows along one axis only, which desktop each belongs to,
and that much it remembers and puts back. Tiling is there for a workspace where you want it, but
you turn it on, and the layout you make is kept, so it becomes part of the arrangement rather than
something that scatters it.

### Which is what virtual desktops were invented for, in 1986

[Henderson and Card](https://dl.acm.org/doi/10.1145/24054.24056) built *Rooms* at Xerox PARC to
attack what they named **"window thrashing"**: the state where the screen is too small for the
work, so the user "must expend considerable effort to keep desired windows visible". Their fix was
multiple virtual workspaces, exploiting the fact that window access clusters by task.

Forty years on, Windows ships virtual desktops that solve the *space* problem and barely touch the
*context* problem: no visible names, no memory of what belongs where, and nothing survives a
reboot. Existing tools each cover a slice (PowerToys Workspaces relaunches layouts, Groupy tabs
windows, TaskbarGroups groups shortcuts), but none does *live context switching with persistence*.

### Attention residue: why unfinished work keeps charging you

[Leroy](https://ideas.repec.org/a/eee/jobhdp/v109y2009i2p168-181.html) found that when people
switch tasks, part of their attention stays with the previous one, and they perform measurably
worse on the new task as a result. The effect is strongest when the previous task was
**unfinished**, time-pressured or emotionally engaging, and it does not fade after a moment's
adjustment.

Fifteen taskbar buttons from four projects are fifteen reminders of things you have not finished.
Stated plainly: Leroy studied cognitive residue, not taskbars. That visible unfinished work
sustains residue is a reasonable inference, not a measured finding.

### How that maps onto what the app does

| The research says | What Deskbar does |
|---|---|
| Work is organised in *spheres*, not windows | Workspaces are named, first-class things you switch between |
| Only 10% of resumptions are fast; the rest are re-finding | A switch restores an entire context at once, with nothing to re-find |
| People leave windows open as recall cues | The cue *is* the workspace, preserved and persisted |
| Window thrashing wastes effort keeping the right windows visible | Other contexts' windows are on another desktop, natively filtered out of the taskbar |
| Unfinished work stays costly while it is in view | Other projects are out of sight, not merely minimised |
| Fragmentation is getting finer | A switch is `Win+Ctrl+Tab`, or one click on the bar |

And the features that exist because manual organisation decays the moment it needs upkeep:
**placement memory** (for the apps you choose, where you last put a window is where it goes next
time, keyed to what the app *is* rather than to a window handle), **rosters** (a workspace remembers which apps belong to
it even when they are closed, which is what makes that memory outlive any single window), and
**renaming** (`RDP` is parsed faster than `Remote Desktop Manager [server-01 - fhd]`, and
retrieval cues work better when they are legible).

### Agentic AI multiplies the contexts, it does not replace them

One thing has changed the shape of a working day faster than any of the research above
anticipated. Supervising coding agents is not one task in one editor. Each agent you have running
wants its own editor window, its own terminal, its own browser tabs, often its own running copy of
the thing under test, and each of those clusters is a context you step into while another agent
works and step out of when it needs you. The agent does the typing; the supervising, reviewing
and deciding still happen in your head, and they happen **several times over, concurrently**.

That is the same working-sphere problem as before, at a count nobody used to reach. Three projects
on the go was a busy day; three agents on one project plus two on another is an ordinary
afternoon, and the windows do not stay tidy on their own. Virtual desktops are the right container
for it, one per line of work, which is why this app puts effort where that count starts to hurt:
every desktop's windows visible at once, most-recently-used switching for the two you are
alternating between, groups for related lines of work, memory of where each window belongs so a
restart does not scatter them, and a command line so the agent can set up its own workspace.

### Who it is for, and who it is not

The benefit scales with **how many unrelated contexts you hold at once**, not with how hard you
work: several projects with distinct toolchains, switching on someone else's schedule, work and
personal life on one machine, contexts that live for days.

If you work on one thing at a time and close it when you are done, this solves a problem you do
not have.

### Where the argument is weak

1. **Cheaper switching is not less switching.** The research suggests *frequency* drives the
   stress. This lowers the cost per switch and may even encourage more of them.
2. **No study measures Deskbar.** Everything above is adjacent research on interruption,
   resumption and window management; the step from "resumption is mostly re-finding" to
   "therefore this helps" is mechanism-level reasoning, not evidence about this product.
3. **Windows already provides the mechanism.** The claim is not that this invents context
   isolation, only that it makes it nameable, persistent and automatic.
4. **The AI argument is an observation, not a finding.** Every other claim above rests on a
   published study. That one rests on how this app's own author works, and it is new enough that
   nobody has measured it. Read it as a description of a workload, not as evidence.

### Sources

- Victor M. González and Gloria Mark, ["Constant, constant, multi-tasking craziness": Managing multiple working spheres](https://dl.acm.org/doi/10.1145/985692.985707), CHI 2004. Working spheres, and the ~3-minutes-per-event figure.
- Gloria Mark, Victor M. González and Justin Harris, [No Task Left Behind? Examining the Nature of Fragmented Work](https://ics.uci.edu/~gmark/CHI2005.pdf), CHI 2005. The fragmentation of knowledge work.
- Gloria Mark, *Attention Span* (Hanover Square Press, 2023). The 2.5-minutes-to-47-seconds figure.
- Chris Parnin and Spencer Rugaber, [Resumption strategies for interrupted programming tasks](https://link.springer.com/article/10.1007/s11219-010-9104-9), Software Quality Journal 19(1), 2011 ([PDF](http://www.chrisparnin.me/pdf/parnin-sqj11.pdf)). The 10% and 7% resumption figures, and cue priming.
- D. Austin Henderson and Stuart K. Card, [Rooms: the use of multiple virtual workspaces to reduce space contention in a window-based graphical user interface](https://dl.acm.org/doi/10.1145/24054.24056), ACM Transactions on Graphics 5(3), 1986 ([PDF](http://rivcons.com/wp-content/uploads/1987/Rooms-TOG.pdf)). Window thrashing.
- Sophie Leroy, [Why is it so hard to do my work? The challenge of attention residue when switching between work tasks](https://ideas.repec.org/a/eee/jobhdp/v109y2009i2p168-181.html), Organizational Behavior and Human Decision Processes 109(2), 2009. Attention residue.

## How it works

- Each workspace is backed by a real Windows virtual desktop, so taskbar filtering is native, with
  no shell hacks, and a crash can never lose a window. Hiding windows with `ShowWindow` was
  considered and rejected for exactly that reason: a hidden window can be orphaned by a crash, a
  window on a virtual desktop cannot.
- The bar is an ordinary top-level window that reclaims "always on top" on every foreground
  change and once a second, because the taskbar and the Start menu are topmost windows too and a
  second click on the taskbar changes no foreground window.
- Window lifecycle comes from WinEvent hooks, with a five-second sweep that repairs what the hooks
  drop under load. Those events can only ever lose windows, never invent them, so the sweep
  checks the real window handles rather than trusting the list.
- Where a window belongs is remembered by **what it is**, not by its window handle: executable
  path plus arguments, with Chromium's `--profile-directory` and `--app-id` folded in so an
  installed web app is not its browser. Firefox is deliberately not keyed by profile, because it
  has no profile flag and every window would collapse into one identity.
- The ordinal colour band keys on a hash of the icon's pixels. Process name, the command line's
  app id and the window's AppUserModelID were each tried first and each measured wrong on real
  windows; the picture is the one thing two identical-looking windows reliably share.
- Tab counts come from UI Automation on a background thread, refreshed at most every four seconds
  unless the title changed.
- A browser window's favicon comes from the same UI Automation pass, which reads the address bar's URL,
  and from the browser's own `Favicons` file in each profile, read with Windows' built-in SQLite
  (winsqlite3) in immutable mode, so it takes no lock and makes no network request.
- Docking uses the shell's app bar registration (`SHAppBarMessage`), the same mechanism the taskbar
  uses to reserve its strip.
- The volume dial talks to Core Audio; choosing a playback device goes through the undocumented
  `IPolicyConfig`, which is the only way to set Windows' default device from a program. The pins
  line reads the taskbar's own pinned list from the registry and never writes it.
- **Other programs ask the running copy rather than touching anything themselves.** The app owns
  `state.json`, the virtual desktops and the window list, so a second process editing any of them
  would race it. It listens on a named pipe only your own Windows account can open, per session;
  `deskbar.cmd`, or the exe started with `ctl`, sends one command and prints the answer.
  Commands run on the app's UI thread through the same code the bar's menus use.
- Everything is persisted, so your workspaces, groups, window names, colours, icon order, the
  bar's width, position and settings, and your shortcut survive both an app restart and a reboot.

### Diagnostics

Three traces (clicks, row geometry, icon sources) sit behind one switch: create the empty marker
file `%APPDATA%\Deskbar\trace.on` (or set `DESKBAR_TRACE=1`) and restart. The log is
`%TEMP%\deskbar-trace.log`, appended across restarts; its first line names which switch turned
it on. The geometry and icon traces write only when their output changes, so the file stays
readable with tracing left on all day. Off by default, and off means nothing touches disk.

## Licence

The source is available under the [PolyForm Strict License 1.0.0](LICENSE): you may read
it, build it and run it for noncommercial purposes, and you may not distribute it or
publish changed versions. Using Deskbar for work is commercial use, and [Deskbar Pro](#deskbar-pro) is the
licence for it. Contributions are welcome under the extra permission in
[CONTRIBUTING.md](CONTRIBUTING.md). This is source-available software, not open source.

## Tech

C# / .NET 10, WPF tray application (Fluent theming, follows your system light and dark mode),
the Windows virtual desktop COM API via Slions.VirtualDesktop, WinEvent hooks plus System.Reactive
for window lifecycle, H.NotifyIcon for the tray, UI Automation for tab counts, Core Audio for the
volume dial, WinRT `Windows.Media.Control` for now-playing, and CSharpFunctionalExtensions for
railway-style error handling.

The domain is deliberately COM-free and heavily unit-tested: about a thousand test methods across
two projects, the great majority in `Deskbar.Core.Tests` and running without touching Windows
at all. Most of the rest construct real WPF windows on an STA thread per test. Nine carry
`Category=Integration`: they create, switch and delete real virtual desktops, activate real
windows, or call github.com, and they are excluded from the routine run below.

## Development

```powershell
dotnet build Deskbar.sln
dotnet test Deskbar.sln --filter "Category!=Integration"
```

The `Category=Integration` tests are excluded from that command on purpose: they create, switch
and delete **real** virtual desktops on the machine running them. Run them deliberately, not
while you are working.

If Deskbar is running on the machine, run the tests on a hidden desktop instead:

```powershell
pwsh scripts/test-hidden.ps1
```

The window tests open hundreds of real windows, and a running Deskbar treats them like any
others: in a tiled workspace it tiles each one and rearranges your windows around it. The script
builds on your desktop, then runs `dotnet test --no-build` on a separate Win32 desktop that
Deskbar cannot see and that never reaches your screen. Each run gets a desktop of its own with a
small 8 MB heap, and nothing started on it outlives the run, so test runs, even several at once,
cannot use up the memory your own desktop needs to create windows. Before it starts, the script
checks that every processor can still register window classes and repairs it if not
(`scripts/user-atoms.ps1`, which you can also run by hand when programs start failing with "Not
enough memory resources"). The four `Category=Screen` tests read real pixels, windows or monitors, which a hidden
desktop does not have, so the script leaves them out; CI runs them. Run on your own desktop
beside a live Deskbar, the window tests refuse to start and say so.

To try a Debug build without touching your real settings, set the environment variable
`DESKBAR_APPDATA` to a scratch folder, given as a full path (a relative one is ignored). Deskbar
then reads and writes under that folder instead of `%APPDATA%`. Leave "Start with Windows" alone
in a Debug build run under the override, since that checkbox still writes the real value. Set the
variable in the shell you start the build from (`$env:DESKBAR_APPDATA = 'C:\scratch\deskbar'` in
PowerShell), not with `setx`: setx makes it permanent for every Deskbar started afterwards, a real
one at login included, and does not reach a shell that is already open. Only one copy runs at a
time, override or not, so exit the running Deskbar from its tray icon before starting the Debug
build.

### Releasing

Releases are signed with a code signing certificate whose key lives on a hardware token, so
the last steps happen on one machine and not in CI.

Before the first signed release:

- `gh` is installed and authenticated with write access to the repository.
- signtool from the Windows SDK is installed, or `$env:SIGNTOOL` points at one.
- The certificate's USB token and its driver are set up, with the certificate in
  `Cert:\CurrentUser\My`. The thumbprint is the certificate's Thumbprint in
  `Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert`.
- Enforcement is switched on with `gh variable set SIGNING_CERT_THUMBPRINT --body <thumbprint>`.
  Renewing the certificate changes the thumbprint, so update the variable before the next
  release, or every release reverts.
- One rehearsal. The version cannot be chosen any more (git computes it), so a rehearsal is a
  real release from `main`: run the workflow by hand (`gh workflow run Release`), mark the
  draft a prerelease (`gh release edit vX --prerelease`) so it never becomes latest, sign and
  publish it with the script, and confirm the guard passes. For the second half, build another
  draft the same way, mark it a prerelease, publish it unsigned by hand and confirm the guard
  reverts it. Delete both with `gh release delete vX --yes --cleanup-tag`.

1. Write the pull request as usual, with a `## Release notes` section in its description,
   written for the people updating: the release that ships the change puts that section, up to
   the next `##` heading, in its notes, beside the sections of every other pull request it
   ships. Nothing is bumped and the title carries no version: each release is numbered one
   above the previous release of `version.json`'s `major.minor` (2.5.432, then 2.5.433), by the
   Release workflow, in its own copy of `version.json` (`scripts/ReleaseVersion.psm1`). A build
   on your machine is `major.minor.<git height>` and its patch says nothing about the release
   numbers. Label the pull request
   `no-release` when the change must not ship on its own yet; it then goes out with the next
   release. Label it `critical-update` when the fix should not wait: copies of Deskbar offer an
   ordinary release at most once a day, and a critical one at once. The release then says so in
   its notes and carries a hidden marker every later release copies forward, so a copy several
   releases behind still sees it (`scripts/ReleaseNotes.psm1`). A minor bump (2.5.0) is a pull
   request that edits `version.json`.
2. Merge it. A merge that changes something under `src/` starts the Release workflow by itself;
   any other merge starts nothing. The workflow looks at everything merged since the last
   published release. It skips quietly when the merged commit is already in a release, or when
   every change under `src/` since then is labelled `no-release`. Otherwise it numbers the merge
   one above the last release, builds it and creates release `vx.y.z` with an unsigned exe, named
   `Deskbar-x.y.z-win-x64.exe`, whose notes collect the `## Release notes` sections of every pull
   request since the last release. Several merges close together release ONCE, from the newest:
   a newer merge cancels the build still running for an older one, and the newer release's notes
   name the older pull requests too, so nothing is lost, and the next number goes to the release
   that does go out. The
   build also skips the tests when CI already passed them on the exact commit that was merged.
   To build by hand instead, for example to retry a failed run, open Actions, pick
   Release and choose Run workflow on `main` (there is no input): it numbers `main`'s head one
   above the last release, refuses a commit that already has a release, and always stops at a
   draft.
   A build from any other branch is `x.y.z+<hash>` and not a release; the workflow refuses it.
3. On the signing machine, with the token plugged in, run
   `scripts/sign-release.ps1 -Tag vx.y.z -Thumbprint <thumbprint>`, for 2.0.0
   `scripts/sign-release.ps1 -Tag v2.0.0 -Thumbprint <thumbprint>`. The token's driver
   prompts for its PIN. The script signs, verifies, uploads and publishes. `-TimestampUrl`
   overrides the timestamp server, and `-NoPublish` uploads the signed exe and leaves the
   release a draft. If an upload or the publish fails, the script keeps the signed files and
   prints where they are and how to finish.
4. The guard job in the Release workflow runs when the release is published. It checks the
   published assets and reverts the release to a draft if anything is unsigned, or if no
   executable is attached.

After a revert the release is a draft again: fix the cause and re-run the script.

Until the certificate exists, the repository variable `SIGNING_CERT_THUMBPRINT` is unset and
step 3 does not happen: the workflow run that the merge started publishes the release itself,
after checking that an executable is attached (the guard does not run for a release the
workflow publishes with its own token, so that check is made there instead). A draft built by
hand is published with `gh release edit vx.y.z --draft=false`, and the guard then only checks
that an executable is attached. Setting the variable switches signing enforcement on, and a
merge's release then waits as a draft for step 3.

GitHub runs a release event from the workflow file at the tag's commit, so the guard only
covers releases whose tag's commit carries this workflow. Never re-publish a release whose
commit does not, which includes every release made before the guard existed: that commit's
own workflow runs instead, rebuilds the exe and replaces the release's asset with an
unsigned one, and nothing reverts it.

The release build also packs `Deskbar-<version>-store.msix` and keeps it as a workflow
artifact, not a release asset. The `store-smoke` job installs that package on the runner and
checks that `deskbar version` answers from it.

The Store submission workflow (`store-submit.yml`) then sends the package to Partner Center. It
runs after every release, once a day, and by hand from the Actions tab (with a dry-run switch).
Each time, it takes the newest package from a successful release run and submits it only when
the Store has an older version and nothing is pending in Partner Center. A release that lands
while an earlier submission is still in certification waits for the daily run, so certification
never restarts. An update goes live by itself once it passes. A failed certification, a draft
left open in Partner Center or a submission held for Publish now fails the daily run, so GitHub
emails about it.

It needs four repository secrets for a Microsoft Entra app that Partner Center trusts with the
Manager role: `STORE_TENANT_ID`, `STORE_CLIENT_ID`, `STORE_CLIENT_SECRET` and
`STORE_SELLER_ID`. Until they are set, every run says so and passes without submitting. It also
needs the repository variable `STORE_PRICE_ID`, the base price tier (`Tier1120` is US$18.99,
`Free` is a free listing): Partner Center reports a market-group price as `Base`, which the Store
CLI will not send back, so the tier is stated outright. The variable is the listing's price, because
every submission sets it: a price changed only in Partner Center is undone by the next run. With
`Free`, the submission also drops the trial, which the draft would otherwise copy from the last
paid submission.
