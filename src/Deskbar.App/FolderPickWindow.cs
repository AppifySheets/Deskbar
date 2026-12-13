using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using CSharpFunctionalExtensions;
using Deskbar.Windows.Monitoring;

namespace Deskbar.App;

// THE FOLDER PICK AS A WINDOW OF ITS OWN (Deskbar task 00a32cb6; Petre: "choose folder dialog should be a proper window
// with the ability to uncheck what i don't want to be offered in the future").
//
// Until then "Start Claude on this" on a task with several folders, or none, opened a pick list: a context menu at the
// pointer, folders first and "Choose a folder…" last. Stopping a folder from being offered was hidden behind a
// right-click on it (task fe32c1a1), which turned the menu into "Always start here" and "Don't offer this", and a
// folder once hidden could only come back with "Offer hidden folders again" on the row menu, all of them at once.
//
// Now the pick is this small modal window, at the pointer:
//   * one row per folder offered, a checkbox and the folder. Clicking the folder starts there, as the menu item did.
//     The checkbox says whether the folder is offered: unticking it is "Don't offer this" (Workspace.HiddenFolders),
//     applied at once, and the row stays, unticked, so a slip is undone by ticking it again;
//   * below them the folders already hidden on the workspace, unticked: ticking one offers it again, one at a time,
//     which the row menu's "Offer hidden folders again" could only do for all of them. A hidden folder can still be
//     started in from here with a click: the window lists it, so refusing the click would only puzzle;
//   * "Always start here" on each row other than the workspace's own folder: makes it the workspace's folder and starts
//     there, as the right-click's item of that name did;
//   * "Choose a folder…" (Windows' own folder picker, as before) and Cancel at the foot. Escape cancels.
// The workspace's own folder (listed beside a differing parent repo) has its box ticked and greyed: it is the user's
// own choice, which only Clear folder on the row menu undoes (WorkspaceManager.HideWorkspaceFolder refuses it too).
// With no workspace to remember a choice on (a free task with an unnamed desktop in front) the boxes and "Always start
// here" are left out, as the right-click was, and the window is a plain pick.
//
// MODAL, and why. The pick list was a menu, and every caller hung "the pick is over" on its Closed (the bar's fade hold,
// the add box's keyboard hand-back). A modal window answers before the call returns, which is how a task with ONE
// folder has always answered, so the callers now have one path instead of two (ClaudeTaskActions.PickFolder returns
// nothing). Windows' folder picker behind "Choose a folder…" was modal already.
//
// TOPMOST, OWNED, AND HELD. The bar and the screen strips are topmost and re-assert it every second (the "topmost is a
// shared band" trap), so an ordinary window opened from them would sink under them. The window is Topmost, owned by
// whichever of the app's windows is under the pointer (an owned window draws above its owner, and is born on its
// screen, at its scaling), and holds OwnMenus while open, which keeps the bar and the strips from climbing over it as
// they would over a menu (OwnMenus.Hold, PictureViewer's reason for it).
//
// Pure UI: what a tick, an untick or "Always start here" does is the caller's (FolderPick's functions), so the window
// knows nothing of workspaces or Claude. The tests drive ClaudeTaskActions through its AskFolder seam and never open it.

/// <summary>What the folder pick window shows, and what its controls do (see <see cref="FolderPickWindow"/>).</summary>
/// <param name="TaskTitle">The task being started, shown above the list so the window says what it is for.</param>
/// <param name="Offered">The folders offered, the likeliest first (ClaudeTaskActions.Folders).</param>
/// <param name="Hidden">The workspace's hidden folders (Workspace.HiddenFolders), listed unticked below.</param>
/// <param name="OwnFolder">The workspace's own folder, whose box cannot be unticked.</param>
/// <param name="CanForget">Whether there is a workspace to remember a tick on; without one the boxes are left out.</param>
/// <param name="Forget">An untick: the folder is not offered again ("Don't offer this").</param>
/// <param name="Offer">A tick on a hidden folder: it is offered again.</param>
/// <param name="AlwaysHere">"Always start here": the folder becomes the workspace's folder.</param>
/// <param name="Browse">"Choose a folder…": Windows' folder picker, none when cancelled.</param>
public sealed record FolderPick(
    string TaskTitle,
    IReadOnlyList<string> Offered,
    IReadOnlyList<string> Hidden,
    Maybe<string> OwnFolder,
    bool CanForget,
    Func<string, Result> Forget,
    Func<string, Result> Offer,
    Func<string, Result> AlwaysHere,
    Func<Maybe<string>> Browse);

internal sealed class FolderPickWindow : Window
{
    // The caption, and the foot's two buttons (the browse one is ClaudeTaskActions.ChooseFolderItem, shared with the row
    // menu's Folders submenu).
    internal const string Caption = "Start Claude in";
    internal const string AlwaysHereText = "Always start here";
    internal const string OfferedTip = "Offered when Claude starts a task here. Untick to stop offering this folder.";
    internal const string HiddenTip = "Not offered any more. Tick to offer it again.";
    internal const string OwnTip = "This workspace's own folder. Clear it from the workspace's Folders menu to stop offering it.";

    readonly FolderPick pick;
    readonly TextBlock error = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Firebrick, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };
    Maybe<string> answer = Maybe<string>.None;

    FolderPickWindow(FolderPick pick)
    {
        this.pick = pick;
        Title = Caption;
        Width = 560;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Icon = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/Deskbar;component/Assets/deskbar.ico"));
        Content = Body();
        // Escape cancels, as a menu's did. IsCancel on the Cancel button would do it too, but only while focus is inside
        // the window, which it is not for a moment after it shows.
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };
        // Placed once its content is laid out (Loaded: SizeToContent has measured it, so its height is real), and again
        // when the move lands it on a screen at another scaling, which resizes it after the first clamp (review).
        Loaded += (_, _) => PlaceAtPointer();
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(PlaceAtPointer, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Shows the pick, modal, at the pointer, and gives back the folder chosen: a row's folder, an "Always start here"
    /// (after <see cref="FolderPick.AlwaysHere"/> succeeded), or Windows' picker's folder. None when it was cancelled.
    /// </summary>
    public static Maybe<string> Ask(FolderPick pick)
    {
        var window = new FolderPickWindow(pick);
        // Owned by the app's window under the pointer, else by the bar (review: an unowned modal window leaves the bar
        // disabled with nothing of its own in front of it). Never by a window that is not shown: WPF refuses that owner.
        var owner = (OwnMenus.WindowUnderPointer() is { } under ? Window.GetWindow(under) : null) is { IsVisible: true } found
            ? found
            : Application.Current?.Windows.OfType<FloatingBar>().FirstOrDefault(w => w.IsVisible);
        if (owner is not null) window.Owner = owner;
        var release = OwnMenus.Hold();
        try
        {
            window.ShowDialog();
        }
        finally
        {
            release();
        }
        return window.answer;
    }

    UIElement Body()
    {
        var rows = new StackPanel();
        pick.Offered.ToList().ForEach(folder => rows.Children.Add(Row(folder, offered: true)));
        // Hidden ones only where a tick can be remembered, and never a folder that is offered anyway (a hidden folder can
        // still be offered when it is the task's own latest session's repo, which the guesses do not filter).
        var hidden = pick.CanForget
            ? pick.Hidden.Where(h => !pick.Offered.Any(o => Same(o, h))).ToList()
            : [];
        if (hidden.Count > 0)
        {
            rows.Children.Add(new TextBlock
            {
                Text = "Not offered",
                Foreground = Brushes.Gray,
                Margin = new Thickness(0, pick.Offered.Count > 0 ? 10 : 0, 0, 4),
            });
            hidden.ForEach(folder => rows.Children.Add(Row(folder, offered: false)));
        }

        var browse = FootButton(ClaudeTaskActions.ChooseFolderItem, () => pick.Browse().Tap(Answer));
        var cancel = FootButton("Cancel", Close);
        cancel.Margin = new Thickness(8, 0, 0, 0);
        var foot = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        foot.Children.Add(browse);
        foot.Children.Add(cancel);

        var body = new StackPanel { Margin = new Thickness(12) };
        body.Children.Add(new TextBlock
        {
            Text = pick.TaskTitle,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 0, 2),
            ToolTip = pick.TaskTitle,
        });
        body.Children.Add(new TextBlock
        {
            Text = pick.CanForget
                ? "Pick the folder to start Claude in. Untick a folder to stop it being offered."
                : "Pick the folder to start Claude in.",
            Foreground = Brushes.Gray,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
        });
        // A long list scrolls rather than growing past the screen; a few folders fit without a scrollbar.
        body.Children.Add(new ScrollViewer { Content = rows, MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        body.Children.Add(error);
        body.Children.Add(foot);
        return body;
    }

    // One folder: [box] [folder, a button that picks it] [Always start here].
    UIElement Row(string folder, bool offered)
    {
        var own = pick.OwnFolder.Map(o => Same(o, folder)).GetValueOrDefault(false);
        var shown = offered && !pick.Hidden.Any(h => Same(h, folder));
        var grid = new Grid { Margin = new Thickness(0, 1, 0, 1) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // The folder itself: a flat button, left-aligned, the whole path (it is what tells two clones of a repo apart).
        // A TextBlock content, so an underscore in a path is not read as an access key.
        var name = new Button
        {
            Content = new TextBlock { Text = folder, TextTrimming = TextTrimming.CharacterEllipsis },
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(6, 3, 6, 3),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            ToolTip = folder,
            Opacity = shown || !pick.CanForget ? 1 : 0.6,
        };
        name.Click += (_, _) => Answer(folder);
        Grid.SetColumn(name, 1);
        grid.Children.Add(name);

        if (!pick.CanForget) return grid;

        var box = new CheckBox
        {
            // An offered folder can still be one hidden on the workspace (the task's own latest session's repo is offered
            // whatever was hidden): its box says hidden, so a tick offers it again for the task's other notes (review).
            IsChecked = own || shown,
            IsEnabled = !own,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            ToolTip = own ? OwnTip : shown ? OfferedTip : HiddenTip,
        };
        // Disabled controls show no tooltip unless told to.
        ToolTipService.SetShowOnDisabled(box, true);
        // Applied at once, so closing the window by any means keeps what was ticked. A refusal puts the box back and says
        // why under the list (a message box from inside a modal, topmost window could open behind it).
        box.Click += (_, _) =>
        {
            var wanted = box.IsChecked == true;
            (wanted ? pick.Offer(folder) : pick.Forget(folder)).Match(
                () =>
                {
                    error.Visibility = Visibility.Collapsed;
                    name.Opacity = wanted ? 1 : 0.6;
                    box.ToolTip = wanted ? OfferedTip : HiddenTip;
                },
                message =>
                {
                    box.IsChecked = !wanted;
                    error.Text = message;
                    error.Visibility = Visibility.Visible;
                });
        };
        Grid.SetColumn(box, 0);
        grid.Children.Add(box);

        if (own) return grid;
        var always = new Button
        {
            Content = new TextBlock { Text = AlwaysHereText },
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Make this the workspace's folder: its tasks start here from now on, without asking",
        };
        always.Click += (_, _) => pick.AlwaysHere(folder).Match(() => Answer(folder), message =>
        {
            error.Text = message;
            error.Visibility = Visibility.Visible;
        });
        Grid.SetColumn(always, 2);
        grid.Children.Add(always);
        return grid;
    }

    static Button FootButton(string text, Action click)
    {
        var button = new Button { Content = new TextBlock { Text = text }, Padding = new Thickness(12, 4, 12, 4) };
        button.Click += (_, _) => click();
        return button;
    }

    void Answer(string folder)
    {
        answer = folder;
        Close();
    }

    static bool Same(string a, string b) =>
        string.Equals(Deskbar.Core.Tasks.ClaudeStart.FolderKey(a), Deskbar.Core.Tasks.ClaudeStart.FolderKey(b), StringComparison.OrdinalIgnoreCase);

    // AT THE POINTER, INSIDE ITS SCREEN'S WORK AREA. Its top-left corner goes a little up-left of the pointer, where the
    // menu used to open, then is pulled back inside the work area of the screen the pointer is on (not the primary's:
    // the switcher's fix in NativeMethods.MonitorFromPoint has the story). In device pixels through SetWindowPos, since
    // WPF's Left and Top are in the units of the window's current screen, which may not be the pointer's.
    void PlaceAtPointer()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (!NativeMethods.GetCursorPos(out var cursor)) return;
        var info = new NativeMethods.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfo(NativeMethods.MonitorFromPoint(cursor, NativeMethods.MONITOR_DEFAULTTONEAREST), ref info)) return;
        // The window's size in device pixels at its current scaling: SizeToContent has measured it by now.
        UpdateLayout();
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var width = (int)Math.Ceiling(ActualWidth * scale);
        var height = (int)Math.Ceiling(ActualHeight * scale);
        var work = info.rcWork;
        var x = Math.Clamp(cursor.X - 40, work.Left, Math.Max(work.Left, work.Right - width));
        var y = Math.Clamp(cursor.Y - 20, work.Top, Math.Max(work.Top, work.Bottom - height));
        NativeMethods.SetWindowPos(hwnd, 0, x, y, 0, 0, NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }
}
