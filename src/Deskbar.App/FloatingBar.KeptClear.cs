using System.Windows.Controls;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.App;

// THE STRIP MENU'S "KEEP NEW WINDOWS OFF THIS SCREEN" (task c32c28bc; the rule is WorkspaceManager.KeptClear.cs and
// Petre's words are in Domain/KeptClearScreen.cs). A right-click on a screen's strip offers it for THAT screen, first
// in the menu, since the strip is the one surface that belongs to one screen. Ticked, the screen is kept clear and the
// apps already on it are allowed; the allowed apps follow as ticked items, and unticking one disallows it. The pipe
// twin is `deskbar.cmd keep-clear`.
//
// Only on the strips: with the window list elsewhere there are no strips, and the pipe is the way (the docs say so).
public partial class FloatingBar
{
    // Puts the screen's items at the top of `menu` (already filled by FillBarMenu). Nothing when the strip's screen has
    // no number or Windows names no monitor for it (SetKeptClear would refuse it anyway).
    void AddKeepClearItems(ContextMenu menu, MonitorBounds screen)
    {
        if (!manager.ScreenNumberAt(screen).TryGetValue(out var number)) return;
        if (!manager.KeptClearOverview().Any(s => s.Screen == number)) return;

        var keptClear = manager.KeptClearScreenNumbers().Contains(number);
        var items = new List<object>();
        var toggle = new MenuItem
        {
            Header = "Keep new windows off this screen",
            IsCheckable = true,
            IsChecked = keptClear,
            Icon = MenuGlyph("⊘"),
            ToolTip = "A new window that opens here moves to another screen, unless its app is allowed here.\n"
                      + "Drag or drop a window here yourself and its app is allowed.",
        };
        // Click, not Checked, like the bar's other checkable items: Checked would also fire when the menu sets the tick.
        toggle.Click += (_, _) => Report(manager.SetKeptClear(number, toggle.IsChecked));
        items.Add(toggle);

        // The allowed apps, each ticked; unticking one takes it off the list. Indented under the toggle by their glyph.
        if (keptClear)
            manager.AllowedOnScreen(number).ToList().ForEach(app =>
            {
                var item = new MenuItem
                {
                    Header = $"Allowed here: {app}",
                    IsCheckable = true,
                    IsChecked = true,
                    Icon = MenuGlyph("✓"),
                };
                item.Click += (_, _) => Report(manager.SetAllowedOnScreen(number, app, item.IsChecked));
                items.Add(item);
            });
        items.Add(new Separator());

        items.Select((item, i) => (item, i)).ToList().ForEach(x => menu.Items.Insert(x.i, x.item));
    }
}
