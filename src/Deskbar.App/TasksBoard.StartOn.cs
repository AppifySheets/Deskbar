using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;

namespace Deskbar.App;

// "START ON" (server-first placement PR 4, section 4 of the mockup .claude-mockups/manage-servers/index.html): where a task's
// sessions start, picked by a person in a task's menu, "Start on ▸" beside "Start Claude on this", setting TaskItem.StartOn
// the way `task start <id> --on <where>` does (TaskService.SetStartOn; "auto" takes the pin off): the pin is stored, then
// the task starts as that item starts it, so the session goes where the pin says (SessionPlacement.WantedFor reads the pin
// first). The list is PlacementChoices.For without "Any server", as the mockup draws it: Auto, This PC, each paired machine
// (greyed while not connected) and each label. With no server paired there is nothing to choose, so it does not show.
public sealed partial class TasksBoard
{
    // The paired servers now (IRemoteLink.Servers). None (the tests, a copy without the link): no Start on anywhere.
    readonly Func<IReadOnlyList<ServerLink>>? pairedServers;

    // The list for a menu, ticking `current`; empty while no server is paired.
    IReadOnlyList<PlacementChoice> StartOnChoices(Maybe<string> current) =>
        pairedServers?.Invoke() is { Count: > 0 } servers ? PlacementChoices.For(servers, anyServer: false, current, ThisPc.Running(manager.State.RemoteLabels)) : [];

    // The task's pin, none for auto.
    Maybe<string> StartOnOf(Guid id) => tasks.Board.Tasks.TryFirst(t => t.Id == id).Bind(t => t.StartOn);

    // A menu's pick: the pin stored, then the start "Start Claude on this" makes. A refused word or pin starts nothing and
    // says why on the task's line, rather than clearing the pin it had.
    void StartOn(Guid id, string word, Action<Guid> start) =>
        Report(Pin(word).Bind(pin => tasks.SetStartOn(id, pin)), id).Tap(() => start(id));

    // "auto" is no pin; any other word is stored as SessionHosting.Parse keeps it, as `task start --on` stores it, and a word
    // it refuses is a failure the caller reports (review of PR 4: it used to clear the pin silently).
    static Result<Maybe<string>> Pin(string word) =>
        SessionHosting.Parse(word).Map(parsed => parsed == SessionHosting.Auto ? Maybe<string>.None : Maybe.From(parsed));
}

internal sealed partial record TasksWindowActions
{
    /// <summary>
    /// The Start on list (server-first placement PR 4) with the given word ticked; empty while no server is paired. None
    /// (the tests), no Start on menu.
    /// </summary>
    public Func<Maybe<string>, IReadOnlyList<PlacementChoice>>? StartOnChoices { get; init; }

    /// <summary>A task's pin (TaskItem.StartOn), none for auto, for the menu's tick.</summary>
    public Func<Guid, Maybe<string>>? StartOnOf { get; init; }

    /// <summary>A menu's Start on pick: the task's id and the word; pins it and starts the task, as `task start --on`.</summary>
    public Action<Guid, string>? StartOn { get; init; }
}
