using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

/// <summary>
/// A task with the tasks linked to it (task links, docs/superpowers/specs/2026-11-25-task-links-design.md): the task it
/// is a duplicate of (<see cref="DuplicateOf"/>, none when it is not one or the original no longer exists), the closed
/// tasks that duplicate it (<see cref="Duplicates"/>, latest first) and the tasks related to it either way
/// (<see cref="Related"/>, open ones first in the pile's order, then closed ones latest first). Made by TaskBoard.Links;
/// SessionBriefing.Links turns it into the text a session reads, and the tasks panel lists it in the open task's thread.
/// </summary>
public sealed record TaskLinks(TaskItem Task, Maybe<TaskItem> DuplicateOf, IReadOnlyList<TaskItem> Duplicates, IReadOnlyList<TaskItem> Related)
{
    /// <summary>The task whose work fixed this one (TaskItem.FixedBy, Deskbar task 29187cc1), when it is still on the board.</summary>
    public Maybe<TaskItem> FixedBy { get; init; }

    /// <summary>The tasks this one's work fixes (TaskBoard.FixesOf), open ones first.</summary>
    public IReadOnlyList<TaskItem> Fixes { get; init; } = [];

    /// <summary>
    /// The links a session's briefing lists beside the task's family (RemoteControl.AroundOf): the related tasks without
    /// the parent, siblings and subtasks the family block already lists. A sibling split off by `task subtask` is related
    /// to the task it came from (TaskBoard.AddSubtask, Deskbar task 06900d4a), and without this the briefing printed that
    /// task twice, with its brief and transcript lines each time, in a budget cut to whole lines. Only the briefing drops
    /// them; the board and the tasks panel keep the link. None when nothing is left.
    /// </summary>
    public Maybe<TaskLinks> Beside(Maybe<TaskFamily> family) =>
        family.Map(f => f.Parent.Map(p => new[] { p }).GetValueOrDefault([]).Concat(f.Siblings).Concat(f.Subtasks).Select(t => t.Id).ToHashSet())
            .GetValueOrDefault([]) is var listed
        && (this with { Related = Related.Where(t => !listed.Contains(t.Id)).ToArray() }) is var kept
        && !kept.IsEmpty
            ? kept
            : Maybe<TaskLinks>.None;

    /// <summary>No link at all: callers print nothing for such a task.</summary>
    public bool IsEmpty => DuplicateOf.HasNoValue && Duplicates.Count == 0 && Related.Count == 0 && FixedBy.HasNoValue && Fixes.Count == 0;
}
