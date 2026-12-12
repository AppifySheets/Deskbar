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

    /// <summary>A pull request was newly put on a task; <paramref name="taskIssue"/> is the task's issue to link, or none.</summary>
    // Each call's subscription leaves `running` when the call ends, so the set does not grow for the app's lifetime; it
    // stays there only while the call is out, so Dispose can still cancel it.
    public void Recorded(IssueLink pullRequest, Maybe<IssueLink> taskIssue)
    {
        var call = new SingleAssignmentDisposable();
        running.Add(call);
        call.Disposable = Observable.FromAsync(() => Put(pullRequest, taskIssue))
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

    async Task<Unit> Put(IssueLink pullRequest, Maybe<IssueLink> taskIssue)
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
            var head = Marker + eol + TaskLink.StartButton(pullRequest)
                + (taskIssue.HasValue ? $" · [Task issue]({taskIssue.Value.Url})" : "") + eol + eol;
            var wrote = await editBody(pullRequest, head + body);
            return Said(wrote.IsSuccess ? $"put the button on {pullRequest.Key}" : $"could not edit {pullRequest.Key}: {wrote.Error}");
        }
        catch (Exception e)
        {
            return Said($"{pullRequest.Key}: {e.Message}");
        }
    }

    static bool HasMarker(string body) =>
        body.TrimStart('\uFEFF').Split('\n', 2)[0].TrimEnd('\r').Trim() == Marker;

    Unit Said(string line)
    {
        trace?.Invoke($"pull request button: {line}");
        return Unit.Default;
    }

    public void Dispose() => running.Dispose();
}
