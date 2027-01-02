---
title: Tiling
summary: Tile windows lays out a workspace's windows on each screen, starting from a grid, and keeps the layout you make.
order: 5
clip: tiling-drop
---

**Tile windows** lays a workspace's windows out on each screen while you are on it, starting from a grid, and keeps whatever layout you make from there.

## How to use it

Turn it on with the tile button at the top of the bar, beside Search, or from the workspace row's menu. Left to itself, Deskbar never changes a window's size or where it sits on screen. Tiling is for a workspace where you want it, and you turn it on.

Rearrange the tiles by dragging:

- Drop a tile on the edge of another to put it above, below or beside that one. It takes half of that tile's room and leaves the rest alone, so two tiles can sit side by side over a third that spans the screen.
- Drop a tile close to the screen's own edge and it gets that whole side.
- Drop a tile on the middle of another to swap the two.
- Drop a tile on a screen that has no tiles yet, close to one of its edges, and it takes that half of the screen. The other half stays open for the next window. Drop it in the middle and it takes the whole screen.
- Drag the separation between two tiles to resize them. Where two separations cross, the drag moves only the part beside the tile you hold, so in four tiles in a square, widening the top left one leaves the bottom two as they are. Once the separations no longer line up, a separation that ends against another one moves whole.

Or rest the pointer on a tile's title bar for half a second. A pill drops in just below the title bar with the app's name, five screen buttons, **Pin here** and **Break out**:

- **Whole screen** gives the window its whole screen. When it is the only tile there, the space kept open beside it goes too. With other tiles on the screen, the window is maximized, and it goes back beside them when you restore it.
- **Left half**, **Right half**, **Top half** and **Bottom half** put the window in exactly that half of its screen. The other tiles share the rest in the arrangement they had. When it is the only tile on the screen, the other half stays open for the next window.
- **Pin here** keeps the tile where it is and at its size while the other tiles move around it (see below). On a pinned tile it reads **Unpin** and is lit. Putting a pinned window in a half from the pill pins it again there.
- **Break out** moves the window to a workspace of its own, as on a window icon's menu.

The button for where the window is now is lit. The pill goes once the pointer leaves the top of the window, or when you start dragging a window.

The layout you make is kept, across restarts too.

### Jumping between tiles

Press `Win+Ctrl+Shift` with an arrow to go to the window on that side of the one you are in. At the edge of a screen it goes on to the next screen. The mouse pointer lands in the middle of the window, so the mouse starts where you are looking.

When several tiles are stacked beside a tall one, the jump goes to the one you used last, so Right and then Left brings you back. From a floating window it goes to the tiles around it, and from a maximized one to the next screen.

Deskbar registers these four shortcuts only while at least one workspace is tiled.

### When a window closes

Normally the tiles beside a closed window grow into its room. Once you have resized tiles on a screen by dragging, they stay the size you gave them instead: the closed window's space stays open, and the next window opens into it. To fill the space yourself, drag a neighbouring tile's edge across it. **Reset to grid** fills it too. **Even out tiles** leaves an open space open, but from then on tiles grow into a closed window's room again.

A window that opened after your resize and closes before anything else changes is the exception. The tiles it moved go back to the sizes they had. A screen holds one open space: a second window closing right beside it makes it bigger, and one closing elsewhere is filled by its neighbours.

To keep the space every time, resized or not, right-click the tile button or the workspace's row and tick **Always keep the space when a window closes**.

To tidy up, the row's menu and the tile button's right-click menu offer **Even out tiles** while a split is off centre. Every split goes back to equal and your shape stays. After that the item reads **Reset to grid**, which forgets the shape and goes back to the automatic grid.

### Where a new window lands

A new window takes a screen that holds no window of the workspace, if there is one, and fills it. Otherwise it goes to the screen of the window you used last. Before you have used any window on the workspace, it stays on the screen it opened on. A screen you keep clear of new windows (see [Where windows go](where-windows-go.md#a-screen-kept-clear)) is never chosen; when that leaves nowhere, the screen with the fewest windows takes it. A window you drop on a screen stays on that screen.

On that screen it takes the whole screen if it is empty, or a space kept open there. Otherwise it goes into the landing column, so the tile you work in keeps its size:

- With two columns or more, new windows stack at the bottom of the right-hand column, and that column's rows even out. No other column moves.
- If you work in the right-hand column, they stack in the left-hand one instead.
- With one window, or one stack running the full width, the first new window opens a column on the right, a third of the screen wide. Your window narrows once, to two thirds, and later windows stack in the new column.

A column holding a pinned tile, or one of the three latest windows of an app you split last, is passed over the same way as the column you work in. With both edge columns passed over, a new third-wide column opens at the right edge and the others narrow evenly.

To keep a tile exactly where it is and at its size, right-click its icon on the bar and choose **Pin here**. New windows and closing windows are laid out around it in the rest of its screen. A window dropped on a pinned tile goes back where it was. Moving or resizing the pinned window yourself pins it again in its new place, and that includes dragging the separator it shares with a neighbour from the neighbour's side. When the right-hand column holds a pinned tile, a new window that needs a column of its own gets it at the left edge, so the pinned tile keeps its width. If a pinned tile is left with nothing beside it on one side, it grows to that edge of the screen until another window lands there. **Unpin** lets it move again. The pin lasts until the window closes or Deskbar restarts. To keep every window of an app out of the landing column's way, right-click one of its icons and tick **Split <app> windows last** (for VS Code, **Split Code windows last**). It covers the app's three latest windows and is kept across restarts.

### Seeing what a new window did

When a window lands, a thick ring in the workspace colour pulses round it twice and fades. Each tile it moved or shrank shows a dashed outline of where it was, which slides into its new place and fades. On the new tile, a label says "*App* opened here" for six seconds, longer while the pointer is on it.

**Undo** on that label puts the tiles back as they were and leaves the new window floating where it is, on top. To float a window later, right-click its icon and tick **Float this window**; untick it to tile the window again. A floating window stays out of tiling until it closes or Deskbar restarts, or until you drag it.

To put a floating window back in the tiles, drag it with the mouse. While you drag, a filled rectangle shows where it will go, and it goes there when you let go, by the same rules as a tile: beside a tile when you let go near that tile's edge, a whole side of the screen near the screen's edge, half of an empty screen near one of its edges. Let go on the middle of a tile and the window splits that tile and takes the half you let go in. A floating window that moves by itself, or that you move with the keyboard, stays floating.

**Break out**, beside Undo, moves the new window to a workspace of its own, right below the one you are on, and takes you there. The new workspace is tiled too, and starts from the automatic grid. The tiles it left go back as they were. It is the same move as **Break out to a new workspace** on a window icon's menu.

## Settings

The gap between tiled windows is on Settings' Windows page. It takes effect when you press Apply.

The four jump shortcuts are on its **Shortcuts** page, one box per direction. The default avoids `Win+Ctrl+Alt` with the arrows because PowerToys' FancyZones can take those to grow a window over several zones.

## From a script

`deskbar.cmd tile-jump left` (or `right`, `up`, `down`) does what the jump shortcut does, and answers the window it went to.

`deskbar.cmd split-last <hwnd> on` does what **Split <app> windows last** does, for the app owning that window. `deskbar.cmd pin-tile <hwnd> on` does what **Pin here** does, and `off` does what **Unpin** does (`lock-tile` is the old name and still works). `deskbar.cmd float <hwnd> on` does what **Float this window** and Undo do, and `off` tiles the window again. The window handle comes from `deskbar.cmd windows`.

## Related

- [Where windows go](where-windows-go.md) covers which desktop a window lands on.
- [The bar](the-bar.md) has the tile button and the row menu.
- [Settings](manage.md) has the gap setting.
