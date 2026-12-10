using System.Collections.Immutable;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;
using Deskbar.Core;
using Deskbar.Core.Domain;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;
using Deskbar.Windows.Claude;

namespace Deskbar.App.Remote;

// THE CLIENT SENDS A TASK'S START TO THE PAIRED SERVER (remote sessions step 3, plan
// docs/superpowers/plans/2026-12-10-remote-sessions-step3.md, PR C; the server's half is RemoteHosting).
//
// ClaudeSessions.Start asks Take first, for every start that passed its one-per-task checks. When the task's repo is set to
// run on the server (`remote run-on`, AppState.SessionHosts), or on the server while this PC is busy and it is, the start
// leaves the local path: the folder is checked (pushed, clean, an upstream for a worktree), and a StartHosted waits here,
// keyed by task, outside the local queue and its cap. A folder that cannot go is started on this PC after all, with the
// reason in the task's status line.
//
// The start is idempotent on the server (RemoteHosting, plan R2), so it is simply sent again, every half minute while the
// link is up, until a row for the task comes back. A running row with its session id joins that session to the task,
// marked with the server's id (TaskSession.Host), which every local sweep then leaves alone. A refused row puts the reason
// in the status line and the next send waits two minutes. A later row saying a joined session ended ends it on the task:
// only a row ends a hosted session, never its absence from this PC's list.
//
// Threads: every method runs on the UI thread (the tasks belong to it). Rows and link changes arrive on pool threads and
// are moved to `ui` at once; git runs on the pool and its awaits come back through the UI's synchronization context.
public sealed class HostedStarts : IDisposable
{
    /// <summary>What Start answers for a start that went to the server: no local session id to attach to.</summary>
    public const string Sent = "sent-to-server";

    static readonly TimeSpan Resend = TimeSpan.FromSeconds(30);
    static readonly TimeSpan AfterRefusal = TimeSpan.FromMinutes(2);
    static readonly TimeSpan Tick = TimeSpan.FromSeconds(15);

    readonly WorkspaceManager manager;
    readonly TaskService tasks;
    readonly IRemoteLink link;
    readonly IGit git;
    readonly Func<Maybe<string>> busyHold;
    readonly IScheduler ui;
    readonly Action<string> trace;
    readonly CompositeDisposable subscriptions = new();
    ImmutableDictionary<Guid, Entry> entries = ImmutableDictionary<Guid, Entry>.Empty;

    // One start waiting for the server: what is sent, the local folder (the session joins with it), when to send next,
    // the last status line written (so a line is written once, not every tick) and the last refusal seen (by its time).
    sealed record Entry(StartHosted Start, string Folder, DateTimeOffset NextSend, string Line, DateTimeOffset? Refused);

    public HostedStarts(WorkspaceManager manager, TaskService tasks, IRemoteLink link, IGit git, Func<Maybe<string>> busyHold,
        IScheduler ui, Action<string> trace)
    {
        this.manager = manager;
        this.tasks = tasks;
        this.link = link;
        this.git = git;
        this.busyHold = busyHold;
        this.ui = ui;
        this.trace = trace;
        subscriptions.Add(link.FromServer.OfType<HostedRows>().ObserveOn(ui).Subscribe(Rows));
        subscriptions.Add(link.Changed.Select(_ => System.Reactive.Unit.Default).Merge(Observable.Interval(Tick, ui).Select(_ => System.Reactive.Unit.Default))
            .ObserveOn(ui).Subscribe(_ => SendDue()));
    }

    /// <summary>
    /// The start, when it goes to the server; none when it starts here. <paramref name="here"/> starts it on this PC, for a
    /// folder the server cannot have (SessionHosting.Folder).
    /// </summary>
    public Maybe<Task<Result<string>>> Take(TaskItem task, string folder, Maybe<string> model, Func<Task<Result<string>>> here)
    {
        if (!SessionHosting.ToServer(SessionHosting.Of(manager.State.SessionHosts, folder), busyHold().HasValue))
            return Maybe<Task<Result<string>>>.None;
        // One start per task, as on this PC: one already waiting, or a live session on the server, is the answer.
        if (entries.ContainsKey(task.Id) || task.Sessions.Any(s => s is { Hosted: true, IsLive: true }))
            return Task.FromResult(Result.Success(Sent));
        return Queue(task, folder, model, here);
    }

    async Task<Result<string>> Queue(TaskItem task, string folder, Maybe<string> model, Func<Task<Result<string>>> here)
    {
        var facts = await Facts(folder);
        var hosted = SessionHosting.Folder(folder, manager.State.ReposFolder, facts);
        if (hosted.IsFailure)
        {
            trace($"hosted starts: {task.Id} starts here: {hosted.Error}");
            Line(task.Id, $"Started on this PC: {hosted.Error}");
            return await here();
        }
        if (entries.ContainsKey(task.Id)) return Result.Success(Sent);
        var start = new StartHosted(task.Id, task.Title, hosted.Value,
            ClaudeStart.Arguments(task, model.GetValueOrDefault(manager.State.ClaudeTaskModelInEffect)).ToValueList(),
            // The briefing and the task record are carried from step 4, which gives the session its task on the server.
            "", "");
        entries = entries.SetItem(task.Id, new Entry(start, folder, ui.Now, "", null));
        trace($"hosted starts: {task.Id} waits for the server ({hosted.Value.Origin}, {hosted.Value.Relative ?? "outside the repos folder"}, {hosted.Value.Branch ?? "main checkout"})");
        SendDue();
        return Result.Success(Sent);
    }

    // The folder's git facts, each read on its own; a failure reads as "none" and SessionHosting.Folder says what is missing.
    async Task<SessionHosting.FolderFacts> Facts(string folder)
    {
        var origin = await git.Run(folder, "remote", "get-url", "origin");
        var upstream = await git.Run(folder, "rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}");
        var status = await git.Run(folder, "status", "--porcelain");
        var ahead = upstream.IsSuccess ? await git.Run(folder, "rev-list", "--count", "@{u}..HEAD") : Result.Success("0");
        return new SessionHosting.FolderFacts(
            origin.IsSuccess && origin.Value.Trim().Length > 0 ? origin.Value.Trim() : Maybe<string>.None,
            upstream.IsSuccess && upstream.Value.Trim().Length > 0 ? upstream.Value.Trim() : Maybe<string>.None,
            status.IsFailure || status.Value.Trim().Length > 0,
            ahead.IsSuccess && int.TryParse(ahead.Value.Trim(), out var n) ? n : 0);
    }

    // Every start whose time has come is sent while the link is up; while it is down each one's line says so.
    void SendDue()
    {
        var status = link.Client;
        var up = status.State == LinkState.Connected && status.PeerFeatures.Contains(LinkFeatures.HostedStart);
        var machine = status.PeerMachine ?? "the other PC";
        foreach (var entry in entries.Values.ToList())
        {
            if (!up)
            {
                Line(entry.Start.TaskId, status.State == LinkState.Connected
                    ? $"Waits for the server: {machine} runs a Deskbar that cannot start sessions yet."
                    : "Waits for the server: not connected.");
                continue;
            }
            Line(entry.Start.TaskId, $"Waits for {machine} to start it.");
            if (entry.NextSend > ui.Now) continue;
            entries = entries.SetItem(entry.Start.TaskId, entry with { NextSend = ui.Now + Resend });
            _ = Send(entry.Start);
        }
    }

    async Task Send(StartHosted start)
    {
        var sent = await link.ToServer(start);
        if (sent.IsFailure) trace($"hosted starts: {start.TaskId} not sent: {sent.Error}");
    }

    // The server's records: joins, refusals and ends.
    void Rows(HostedRows rows)
    {
        var machine = link.Client.PeerMachine ?? "the other PC";
        foreach (var row in rows.Rows)
        {
            if (entries.TryGetValue(row.TaskId, out var entry))
            {
                if (row is { State: HostedState.Running, SessionId: { Length: > 0 } sessionId })
                    Join(entry, sessionId, machine);
                else if (row.State == HostedState.Refused && row.Since != entry.Refused)
                {
                    entries = entries.SetItem(row.TaskId, entry with { Refused = row.Since, NextSend = ui.Now + AfterRefusal });
                    Line(row.TaskId, $"{machine} did not start it: {row.Problem}. Tried again in two minutes.", force: true);
                }
                else if (row.State == HostedState.Starting)
                    Line(row.TaskId, $"Starting on {machine}…");
            }
            else if (row is { State: HostedState.Ended, SessionId: { Length: > 0 } ended }
                     && tasks.Board.Tasks.Any(t => t.Id == row.TaskId && t.Sessions.Any(s => s is { Hosted: true, IsLive: true } && s.Id == ended)))
            {
                trace($"hosted starts: {row.TaskId}'s session {ended} ended on {machine}");
                tasks.SessionEnded(ended);
            }
        }
    }

    void Join(Entry entry, string sessionId, string machine)
    {
        // Without the server's id the session would join as one of this PC's and the next reconcile would end it for not
        // being listed here; the row comes again after the next poll, by when the link knows it.
        if (link.Client.PeerId is not { } server) return;
        entries = entries.Remove(entry.Start.TaskId);
        var session = tasks.NewSession(sessionId, entry.Folder) with { Host = server };
        tasks.Join(entry.Start.TaskId, session)
            .Tap(() => tasks.SetStatusLine(entry.Start.TaskId, $"Running on {machine}."))
            .TapError(e => trace($"hosted starts: {entry.Start.TaskId} could not join {sessionId}: {e}"));
        trace($"hosted starts: {entry.Start.TaskId} runs on {machine} as {sessionId}");
    }

    // The task's status line, written once per change: the tick would otherwise rewrite it every 15 seconds.
    void Line(Guid taskId, string line, bool force = false)
    {
        if (entries.TryGetValue(taskId, out var entry))
        {
            if (!force && entry.Line == line) return;
            entries = entries.SetItem(taskId, entry with { Line = line });
        }
        tasks.SetStatusLine(taskId, line).TapError(e => trace($"hosted starts: no status line on {taskId}: {e}"));
    }

    public void Dispose() => subscriptions.Dispose();
}
