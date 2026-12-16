using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// Manage's "Projects" block (step 1 of the project assistant design, 2026-12-16; Core's TaskProjects has the model and its
// rules, InboxProjects what the Inbox does with it; `deskbar.cmd project` is the remote twin).
//
// EACH PROJECT is a row: its name, its workspaces as names separated by commas, Save and Remove. A blank row under them
// adds one. Every change goes through TaskProjects (Set, Remove, Rename) and WorkspaceManager.SaveProjects, so a workspace
// typed into one project leaves any other, as the pipe's `project set` does. A name the bar does not have is refused,
// naming it, and nothing changes.
//
// THE SUGGESTED PROJECTS (TaskProjects.Suggested, Petre's first guess on the design) are only a button: nothing is seeded.
// Its tooltip says what it would add; a workspace already in a project, or missing from the bar, is skipped.
//
// REDRAWN when the projects or the workspaces' names change (a `project set` from the pipe shows here), not on every state
// pulse: StateChanged fires on every window move, and rebuilding the rows would throw away what is being typed.
public partial class ManageWindow
{
    string shownProjects = "";

    void StartProjects()
    {
        ShowProjects();
        var watch = manager.StateChanged.Subscribe(_ => Dispatcher.InvokeAsync(ShowProjects));
        Closed += (_, _) => watch.Dispose();
    }

    void ShowProjects()
    {
        var projects = manager.State.Projects;
        var signature = string.Join('\n', projects.Select(p => $"{p.Id}|{p.Name}|{WorkspaceNames(p)}"))
            + "#" + string.Join(',', manager.State.Workspaces.Select(w => w.Name));
        if (signature == shownProjects) return;
        shownProjects = signature;
        ProjectsPanel.Children.Clear();
        projects.ToList().ForEach(p => ProjectsPanel.Children.Add(ProjectRow(p)));
        ProjectsPanel.Children.Add(ProjectRow(null));
        ProjectsPanel.Children.Add(SuggestedButton());
    }

    // The project's workspaces by name, in its order; an id the bar no longer has is left out.
    string WorkspaceNames(TaskProject project) =>
        string.Join(", ", project.Workspaces.Select(id => manager.State.Workspaces.TryFirst(w => w.Id == id))
            .Where(w => w.HasValue).Select(w => w.Value.Name));

    // One project's row, or the blank row that adds one (project null).
    UIElement ProjectRow(TaskProject? project)
    {
        var name = new TextBox { Text = project?.Name ?? "", Width = 130, Margin = new Thickness(0, 0, 6, 0), VerticalContentAlignment = VerticalAlignment.Center };
        var workspaces = new TextBox { Text = project is null ? "" : WorkspaceNames(project), MinWidth = 260, Margin = new Thickness(0, 0, 6, 0), VerticalContentAlignment = VerticalAlignment.Center };
        var save = new Button { Content = project is null ? "Add" : "Save", Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(0, 0, 6, 0) };
        save.Click += (_, _) => SaveProject(project, name.Text, workspaces.Text);
        var row = new DockPanel { Margin = new Thickness(0, 3, 0, 0), LastChildFill = true };
        DockPanel.SetDock(name, Dock.Left);
        row.Children.Add(name);
        if (project is not null)
        {
            var remove = new Button { Content = "Remove", Padding = new Thickness(10, 2, 10, 2) };
            remove.Click += (_, _) => Apply(TaskProjects.Remove(manager.State.Projects, project.Id.ToString()));
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove);
        }
        DockPanel.SetDock(save, Dock.Right);
        row.Children.Add(save);
        row.Children.Add(workspaces);
        return row;
    }

    // Save: a rename first when the name changed, then the workspaces; Add: a new project. Every workspace name must be on
    // the bar, or nothing changes.
    void SaveProject(TaskProject? project, string name, string workspaceText)
    {
        var names = workspaceText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var resolved = names.Select(n => manager.State.Workspaces.TryFirst(w => string.Equals(w.Name, n, StringComparison.OrdinalIgnoreCase))
            .ToResult($"There is no workspace named '{n}'.")).Combine("\n");
        // The blank row adds: a name already taken is refused rather than replacing that project's workspaces (review
        // finding); `project set` is the one that replaces by name.
        if (project is null && TaskProjects.Named(manager.State.Projects, name).HasValue)
        {
            Complain($"There is already a project named '{name.Trim()}'. Change its row instead.");
            return;
        }
        var renamed = project is null || project.Name == name.Trim()
            ? Result.Success(manager.State.Projects)
            : TaskProjects.Rename(manager.State.Projects, project.Id.ToString(), name);
        Apply(resolved.Bind(found => renamed.Bind(projects =>
            TaskProjects.Set(projects, name, found.Select(w => w.Id).ToArray(), Guid.NewGuid))));
    }

    void Apply(Result<IReadOnlyList<TaskProject>> projects)
    {
        projects.Bind(manager.SaveProjects).TapError(Complain);
        // Redrawn even when the write failed or changed nothing, so the rows show what is stored.
        shownProjects = "";
        ShowProjects();
    }

    // "Add the suggested projects": the first guess from the design, resolved against the bar (TaskProjects.Suggest).
    UIElement SuggestedButton()
    {
        var suggestions = TaskProjects.Suggest(manager.State.Projects, n =>
            manager.State.Workspaces.TryFirst(w => string.Equals(w.Name, n, StringComparison.OrdinalIgnoreCase)).Map(w => w.Id));
        var adds = suggestions.Where(s => s.Adds).ToArray();
        var button = new Button
        {
            Content = "Add the suggested projects", Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(0, 8, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left, IsEnabled = adds.Length > 0,
        };
        button.ToolTip = adds.Length == 0
            ? "Every suggested project is here already, or its workspaces are taken or not on the bar."
            : "Adds: " + string.Join("; ", adds.Select(s => $"{s.Name} ({string.Join(", ", s.Workspaces.Select(id => manager.State.Workspaces.First(w => w.Id == id).Name))})"));
        button.Click += (_, _) => Apply(Result.Success(TaskProjects.WithSuggested(manager.State.Projects, suggestions, Guid.NewGuid)));
        ToolTipService.SetShowOnDisabled(button, true);
        var panel = new StackPanel();
        panel.Children.Add(button);
        var skipped = suggestions.SelectMany(s => s.Skipped).ToArray();
        if (adds.Length > 0 && skipped.Length > 0)
            panel.Children.Add(new TextBlock { Text = "Skipped: " + string.Join(", ", skipped), Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
        return panel;
    }
}
