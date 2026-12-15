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
// open tasks, distinct), the repositories the open tasks have pull requests in (TaskIssueWriter.PullRequestRepos: a deploy
// repository is reached only that way, task 6d442b00; noted as such, since no task's issue goes there), plus any owner or
// repository that already has a switch, so a switch never disappears from view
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

    // What the panel last showed, as text. A redraw whose rows come out the same is skipped: StateChanged fires on every
    // window move, and rebuilding the panel under the pointer could swallow a click.
    string shownTaskIssues = "";

    void ShowTaskIssues()
    {
        if (taskIssues is null) return;
        var switches = manager.State.TaskIssueSwitches;
        var worked = taskIssues.OpenTaskRepos();
        // A repository the open tasks reach only by pull request (a deploy repository, task 6d442b00) is listed too, with a
        // note saying no task's issue goes there: issues follow the repository a task's session runs in.
        var pullRequestOnly = taskIssues.PullRequestRepos().Except(worked).ToHashSet();
        var repos = worked.Concat(pullRequestOnly).Concat(switches.Repos.Keys).Distinct().Order().ToArray();
        var owners = repos.Select(r => r.Split('/')[0]).Concat(switches.Owners.Keys).Distinct().Order().ToArray();
        var rows = owners
            .SelectMany(owner => new[] { (Key: owner, Stored: switches.Owners, Note: OwnerNote(owner, switches), Indent: 0.0, Weight: FontWeights.SemiBold) }
                .Concat(repos.Where(r => r.StartsWith(owner + "/", StringComparison.Ordinal))
                    .Select(repo => (Key: repo, Stored: switches.Repos, Note: pullRequestOnly.Contains(repo) ? PullRequestOnlyNote : RepoNote(repo), Indent: 20.0, Weight: FontWeights.Normal))))
            .ToArray();
        var signature = string.Join('\n', rows.Select(r => $"{r.Key}|{(r.Stored.TryGetValue(r.Key, out var on) ? on.ToString() : "-")}|{r.Note}"));
        if (signature == shownTaskIssues) return;
        shownTaskIssues = signature;
        TaskIssuesPanel.Children.Clear();
        if (rows.Length == 0)
            TaskIssuesPanel.Children.Add(new TextBlock { Text = "No open task works in a GitHub repository yet.", Opacity = 0.75 });
        rows.ToList().ForEach(r => TaskIssuesPanel.Children.Add(TaskIssueRow(r.Key, r.Stored, r.Note, r.Indent, r.Weight)));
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
        var next = TaskIssueRepos.NextSwitch(map.TryGetValue(key, out var now) ? now : Maybe<bool>.None);
        manager.SetTaskIssueSwitch(key, next).TapError(Complain);
        // Rebuilt even when the write failed or changed nothing (the signature is cleared), so the box shows the stored
        // state, not WPF's own cycle.
        shownTaskIssues = "";
        ShowTaskIssues();
    }

    // An owner's switch, or its default, covers only its PRIVATE repositories (final review F2): a public repository is on
    // only by its own switch, so "on" alone would overstate it. The default is on only for the gh login's own account
    // (final review F1): an organisation with no switch, even one the login administers, is off until switched on.
    string OwnerNote(string owner, IssueRepoSwitches switches) =>
        switches.Owners.TryGetValue(owner, out var on) ? (on ? "on for private repositories" : "off")
        : taskIssues!.OwnerOn(owner) is { HasValue: true } mine ? (mine.Value ? "on for private repositories" : "off until switched on")
        : "not known yet";

    // A repository the open tasks have only pull requests in (task 6d442b00). Its switch is kept and shown by the box, but
    // new task issues go to the repository a task's session runs in, so the note says that instead of an on/off the writer
    // would rarely act on: it asks gh about such a repository only when a task already has its briefing issue there (one
    // picked up from an issue in it), so the state would otherwise stay "not known yet".
    const string PullRequestOnlyNote = "only pull requests here; a task's issue goes to the repository its session runs in";

    // Unknown facts say "not known yet", except where the owner is known to be off: the repository has no switch (an
    // explicit one would make it known), so it is off until switched on.
    string RepoNote(string repo) =>
        (taskIssues!.EffectiveOn(repo) is { HasValue: true } on ? (on.Value ? "on" : "off")
            : taskIssues.OwnerOn(repo.Split('/')[0]) is { HasValue: true, Value: false } ? "off until switched on"
            : "not known yet")
        + (taskIssues.KnownKind(repo) is { HasValue: true } kind && kind.Value == RepoKind.Public
            ? $", issues go to {TaskIssueRepos.Target(repo, RepoKind.Public)} (private)"
            : "");
}
