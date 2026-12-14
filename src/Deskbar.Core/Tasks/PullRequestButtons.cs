using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

/// <summary>A pull request's description as GitHub holds it, and the login that opened the pull request.</summary>
public sealed record PullRequestBody(string Body, string Author);

// THE BUTTON ATOP A PULL REQUEST (task issue, spec docs/superpowers/specs/2026-12-10-task-issue-design.md, "The button").
//
// When a pull request is newly put on a task, its description gets the "Start a Deskbar task" button as a first line,
// behind a hidden marker (`<!-- deskbar:start -->`) so the edit happens once: a description whose first line is the
// marker is never touched again, by this or any later run, and the text a person wrote follows unchanged.
//
// Only pull requests the gh login opened are touched: a colleague's description is not Deskbar's to edit. An unknown
// login or another author is left alone and traced. The task issue's link goes beside the button only when the caller
// passes one, and the caller (the App) passes one only when the issue lives in the pull request's own repository: a
// private companion issue named in a public pull request would leak the companion's name.
//
// THE TASK'S OWN LINK GOES ON THE SAME LINE (task 137c3233, Petre: "i don't have the deskbar task link anymore"). The
// briefing asks every session to put its task's link atop its pull request, and many sessions do not: of the fifteen
// pull requests before this change, eight carried the button and no task link, so the way back from GitHub to the task
// was gone. The caller passes the task the pull request was put on, and the line gets `[Deskbar task 1a2b3c4d](...)`
// first, ahead of the button, unless the description already links that task (a session that did follow the briefing
// is not doubled). The task id is no secret: it is what the briefing itself writes there.
//
// One attempt per pull request: the body is read, then read AGAIN right before the write (a person may have edited it in
// between, and the write replaces the whole description), then written. A failure is traced and never retried in a loop.
// All gh work starts on `background` (the UI thread never waits on it) and nothing is marshalled to the board.
public sealed class PullRequestButtons(
    Func<IssueLink, Task<Result<PullRequestBody>>> readBody,
    Func<IssueLink, string, Task<Result>> editBody,
    Func<Maybe<string>> login,
    IScheduler scheduler,
    IScheduler? background = null,
    Action<string>? trace = null) : IDisposable
{
    /// <summary>The hidden first line that says the button is already there.</summary>
    public const string Marker = "<!-- deskbar:start -->";

    readonly CompositeDisposable running = new();

    /// <summary>
    /// A pull request was newly put on a task; <paramref name="taskIssue"/> is the task's issue to link, or none, and
    /// <paramref name="task"/> the task whose own link goes first on the button's line, or none.
    /// </summary>
    // Each call's subscription leaves `running` when the call ends, so the set does not grow for the app's lifetime; it
    // stays there only while the call is out, so Dispose can still cancel it.
    public void Recorded(IssueLink pullRequest, Maybe<IssueLink> taskIssue, Maybe<Guid> task = default)
    {
        var call = new SingleAssignmentDisposable();
        running.Add(call);
        call.Disposable = Observable.FromAsync(() => Put(pullRequest, taskIssue, task))
            .SubscribeOn(background ?? scheduler)
            .Finally(() => running.Remove(call))
            .Subscribe(_ => { }, e => trace?.Invoke($"pull request button: {pullRequest.Key}: {e.Message}"));
    }

    /// <summary>
    /// The task issue to link beside a pull request's button: the task's Briefing issue, and only when it lives in the
    /// pull request's own repository (owner and repository compared without case). An issue in a private companion
    /// repository would show the companion's name in a public pull request, so a companion gives none (spec
    /// docs/superpowers/specs/2026-12-10-task-issue-design.md, "The button"). Here, in Core, so the rule is tested.
    /// </summary>
    public static Maybe<IssueLink> TaskIssueFor(IssueLink pullRequest, Maybe<IssueLink> briefing) =>
        briefing.Where(issue =>
            issue.Owner.Equals(pullRequest.Owner, StringComparison.OrdinalIgnoreCase)
            && issue.Repo.Equals(pullRequest.Repo, StringComparison.OrdinalIgnoreCase));

    async Task<Unit> Put(IssueLink pullRequest, Maybe<IssueLink> taskIssue, Maybe<Guid> task)
    {
        try
        {
            var me = login();
            var first = await readBody(pullRequest);
            if (first.IsFailure) return Said($"could not read {pullRequest.Key}: {first.Error}");
            if (!me.HasValue || !me.Value.Equals(first.Value.Author, StringComparison.OrdinalIgnoreCase))
                return Said($"{pullRequest.Key} is not one {(me.HasValue ? me.Value : "an unknown login")} opened, left alone");
            if (HasMarker(first.Value.Body)) return Said($"{pullRequest.Key} already has the button");

            // Read again right before writing: the write replaces the whole description.
            var again = await readBody(pullRequest);
            if (again.IsFailure) return Said($"could not read {pullRequest.Key} again: {again.Error}");
            if (HasMarker(again.Value.Body)) return Said($"{pullRequest.Key} got the button meanwhile");

            var body = again.Value.Body;
            var eol = body.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            var head = Marker + eol + TaskLinkFor(task, body) + TaskLink.StartButton(pullRequest)
                + (taskIssue.HasValue ? $" · [Task issue]({taskIssue.Value.Url})" : "") + eol + eol;
            var wrote = await editBody(pullRequest, head + body);
            return Said(wrote.IsSuccess ? $"put the button on {pullRequest.Key}" : $"could not edit {pullRequest.Key}: {wrote.Error}");
        }
        catch (Exception e)
        {
            return Said($"{pullRequest.Key}: {e.Message}");
        }
    }

    // The task's own link and a separator ahead of the button, or nothing: no task was passed, or the description already
    // links this task (the session followed the briefing), in either of TaskLink's forms.
    static string TaskLinkFor(Maybe<Guid> task, string body) =>
        task.HasValue
        && !body.Contains(TaskLink.Web(task.Value), StringComparison.OrdinalIgnoreCase)
        && !body.Contains(TaskLink.App(task.Value), StringComparison.OrdinalIgnoreCase)
            ? TaskLink.Markdown(task.Value) + " · "
            : "";

    /// <summary>
    /// <paramref name="body"/> without the head <see cref="Put"/> wrote (the marker line and the button's line), or as given
    /// when it does not open with the marker.
    /// </summary>
    // Deskbar task 6fa3e0a8: a task made from a pull request quotes its description (InboxRules.Described), and the prompt
    // line shows that description's opening words as "the request". With the head in it, the WEB-728 session's request read
    // "https://github.com/gepha-geo/stock/pull/773 <!-- deskbar:start --> [![Start a Deskbar task](https://deskbar.app/...",
    // all of its excerpt spent on GitHub's button and none on what was asked. The head is only ever the marker and the one
    // line after it (Put above), so exactly those two lines go, with the blank lines after them.
    public static string WithoutHead(string body) =>
        HasMarker(body)
            ? string.Join('\n', body.TrimStart('\uFEFF').Split('\n').Skip(2)).TrimStart('\r', '\n')
            : body;

    static bool HasMarker(string body) =>
        body.TrimStart('\uFEFF').Split('\n', 2)[0].TrimEnd('\r').Trim() == Marker;

    Unit Said(string line)
    {
        trace?.Invoke($"pull request button: {line}");
        return Unit.Default;
    }

    public void Dispose() => running.Dispose();
}
