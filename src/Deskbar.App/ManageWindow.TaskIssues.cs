using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// Manage's "Task issues on GitHub" block (spec docs/superpowers/specs/2026-12-10-task-issue-design.md, "Which repository,
// and when the issue is opened"; AppState.TaskIssueSwitches; `deskbar.cmd task-issues` is the remote twin).
//
// WHAT IS LISTED: the repositories the open tasks work in (TaskIssueWriter.OpenTaskRepos, TaskIssueRepos.RepoOf over the
// open tasks, distinct), plus any owner or repository that already has a switch, so a switch never disappears from view
// just because no task uses it now. Grouped by owner: an owner row, then its repositories under it.
//
// EACH ROW is a three-state checkbox: ticked = switched on, unticked = switched off, filled square = no switch (the
// default). A click cycles on, off, default, and writes through WorkspaceManager.SetTaskIssueSwitch (default is
// Maybe.None, which removes the switch). WPF's own cycle would go default, off, on, so Click overrides it: the next state
// is computed from the STORED switch, and the box is redrawn from the state the write produces.
//
// THE GREY NOTE beside a row is the effective state, from the writer's read-only accessors (EffectiveOn, OwnerOn,
// KnownKind). They hold only what gh has already answered; Manage never calls gh. "not known yet" means the writer has not
// learned it (the login, or a repository's visibility, which it asks only while the repository could be on). A public
// repository's note adds where its issues go: its private "-tasks" companion.
//
// REDRAWN on every state change (a switch from the pipe shows here) and when Manage is activated (the writer may have
// learned a visibility meanwhile). Rebuilt from scratch each time: the list is short.
public partial class ManageWindow
{
    readonly TaskIssueWriter? taskIssues;

    void StartTaskIssues()
    {
        if (taskIssues is null)
        {
            TaskIssuesPanel.Visibility = Visibility.Collapsed;
            return;
        }
        ShowTaskIssues();
        var watch = manager.StateChanged.Subscribe(_ => Dispatcher.InvokeAsync(ShowTaskIssues));
        Activated += (_, _) => ShowTaskIssues();
        Closed += (_, _) => watch.Dispose();
    }

    void ShowTaskIssues()
    {
        if (taskIssues is null) return;
        var switches = manager.State.TaskIssueSwitches;
        var repos = taskIssues.OpenTaskRepos().Concat(switches.Repos.Keys).Distinct().Order().ToArray();
        var owners = repos.Select(r => r.Split('/')[0]).Concat(switches.Owners.Keys).Distinct().Order().ToArray();
        TaskIssuesPanel.Children.Clear();
        if (owners.Length == 0)
            TaskIssuesPanel.Children.Add(new TextBlock { Text = "No open task works in a GitHub repository yet.", Opacity = 0.75 });
        owners.ToList().ForEach(owner =>
        {
            TaskIssuesPanel.Children.Add(TaskIssueRow(owner, switches.Owners, OwnerNote(owner, switches), 0, FontWeights.SemiBold));
            repos.Where(r => r.StartsWith(owner + "/", StringComparison.Ordinal)).ToList().ForEach(repo =>
                TaskIssuesPanel.Children.Add(TaskIssueRow(repo, switches.Repos, RepoNote(repo), 20, FontWeights.Normal)));
        });
    }

    // One three-state row: the box named by the key, and the grey note after it.
    UIElement TaskIssueRow(string key, IReadOnlyDictionary<string, bool> stored, string note, double indent, FontWeight weight)
    {
        var box = new CheckBox
        {
            IsThreeState = true,
            Content = key,
            FontWeight = weight,
            IsChecked = stored.TryGetValue(key, out var on) ? on : null,
            VerticalAlignment = VerticalAlignment.Center,
        };
        box.Click += (_, _) => SwitchTaskIssue(key);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(indent, 3, 0, 0) };
        row.Children.Add(box);
        row.Children.Add(new TextBlock
        {
            Text = note,
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Brushes.Gray,
        });
        return row;
    }

    // The next state of a click, from what is stored: no switch -> on -> off -> no switch.
    void SwitchTaskIssue(string key)
    {
        var switches = manager.State.TaskIssueSwitches;
        var map = key.Contains('/') ? switches.Repos : switches.Owners;
        Maybe<bool> next = map.TryGetValue(key, out var now) ? now ? false : Maybe<bool>.None : true;
        manager.SetTaskIssueSwitch(key, next).TapError(Complain);
        // Redrawn even when the write failed or changed nothing, so the box shows the stored state, not WPF's own cycle.
        ShowTaskIssues();
    }

    string OwnerNote(string owner, IssueRepoSwitches switches) =>
        switches.Owners.TryGetValue(owner, out var on) ? (on ? "on" : "off")
        : taskIssues!.OwnerOn(owner) is { HasValue: true } mine ? (mine.Value ? "on for private repositories" : "off")
        : "not known yet";

    string RepoNote(string repo) =>
        (taskIssues!.EffectiveOn(repo) is { HasValue: true } on ? (on.Value ? "on" : "off") : "not known yet")
        + (taskIssues.KnownKind(repo) is { HasValue: true } kind && kind.Value == RepoKind.Public
            ? $", issues go to {TaskIssueRepos.Target(repo, RepoKind.Public)} (private)"
            : "");
}
