using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;
using Deskbar.Core;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.App.Remote;

// THIS PC SHOWS A HOSTED SESSION'S PERMISSION QUESTIONS (plan docs/superpowers/plans/2026-12-11-hosted-permission-
// cards.md). The paired server holds every question a session it runs for this PC's tasks asks, and sends the set of them
// (HostedQuestionRelay). This class hands each set to RemoteControl.HostedQuestions, which keeps the copies a card would
// show and puts them on the desk, and sends the user's click on a copy back to the server as a decision.
//
// Sets are applied in the order the server made them: one older than the last applied on this connection is dropped
// (R2). The first set applied on a connection "settles" the copies (CardsUnsettled): until then a hosted session's dialog
// question is not reworded to the terminal, since its copy may simply not have come yet (R4).
//
// The link going down leaves the copies as they are: a click then says the server is not connected and the card stays,
// and the next connection's set corrects whatever changed meanwhile.
//
// Several servers (docs/superpowers/specs/2026-12-12-server-first-placement-design.md, PR 1): every set, row and refusal
// names the server it came from, and the order, the "settled" mark and the rows' relay flag are kept per server. A
// session's questions belong to the server that runs it (TaskService.HostOf), and a click on a copy goes to the server the
// copy came from (its Host on the desk).
//
// Threads: the desk, the board and this class's state live on the UI thread (`ui`); a click's send runs on the pool, and a
// failed one puts the copy back on the UI thread.
public sealed class HostedQuestionMirror : IDisposable
{
    readonly PermissionDesk desk;
    readonly TaskService tasks;
    readonly IRemoteLink link;
    readonly IScheduler ui;
    readonly Action<string> trace;
    readonly CompositeDisposable subscriptions = new();
    // UI thread only, each by server id: the last set's number on the server's current connection (absent: none yet),
    // whether its latest rows say it relays cards (absent until its first rows), and the task each answer sent was for, so
    // a refusal can be noted there.
    ImmutableDictionary<Guid, long> lastSeq = ImmutableDictionary<Guid, long>.Empty;
    ImmutableDictionary<Guid, bool> rowsRelay = ImmutableDictionary<Guid, bool>.Empty;
    // Each answer's task and when it was sent (pruned after RememberAnswers), and the questions answered here that the
    // server's sets still list: a set made just before the answer reached the server would otherwise put the card back
    // for a moment, and a second click would then be refused (the review of the code).
    ImmutableDictionary<Guid, (Guid Task, DateTimeOffset At)> answered = ImmutableDictionary<Guid, (Guid, DateTimeOffset)>.Empty;
    // By question id, the server it was answered to: a server's set clears only its own.
    ImmutableDictionary<Guid, Guid> inFlight = ImmutableDictionary<Guid, Guid>.Empty;
    static readonly TimeSpan RememberAnswers = TimeSpan.FromHours(1);

    /// <param name="apply">RemoteControl.HostedQuestions: the server's id and its set, on the UI thread.</param>
    public HostedQuestionMirror(PermissionDesk desk, TaskService tasks, IRemoteLink link, Action<Guid, IReadOnlyList<HostedQuestion>> apply,
        IScheduler ui, Action<string> trace)
    {
        this.desk = desk;
        this.tasks = tasks;
        this.link = link;
        this.ui = ui;
        this.trace = trace;

        // A new connection to a server: its sets count from scratch, and its copies are unsettled until its first set. The
        // set of connected servers against the one before, so each server that has just connected counts once.
        subscriptions.Add(link.Changed.StartWith(Unit.Default)
            .Select(_ => link.Servers.Where(s => s.Status.State == LinkState.Connected).Select(s => s.Id).ToImmutableHashSet())
            .Scan((Before: ImmutableHashSet<Guid>.Empty, Now: ImmutableHashSet<Guid>.Empty), (seen, now) => (seen.Now, now))
            .Select(seen => seen.Now.Except(seen.Before))
            .Where(arrived => arrived.Count > 0)
            .ObserveOn(ui)
            .Subscribe(arrived => lastSeq = lastSeq.RemoveRange(arrived)));
        subscriptions.Add(link.FromServer.Of<HostedRows>().ObserveOn(ui)
            .Subscribe(m => rowsRelay = rowsRelay.SetItem(m.Server, m.Message.RelaysCards)));
        subscriptions.Add(link.FromServer.Of<HostedQuestions>().ObserveOn(ui).Subscribe(m =>
        {
            var (server, set) = m;
            if (lastSeq.TryGetValue(server, out var last) && set.Seq <= last) return;
            lastSeq = lastSeq.SetItem(server, set.Seq);
            // An answered question stays off until a set of its server no longer lists it.
            var listed = set.Questions.Select(q => q.Id).ToHashSet();
            inFlight = inFlight.RemoveRange(inFlight.Where(f => f.Value == server && !listed.Contains(f.Key)).Select(f => f.Key));
            try
            {
                apply(server, set.Questions.Where(q => !inFlight.ContainsKey(q.Id)).ToList());
            }
            catch (Exception e)
            {
                // Not expected; one bad set must not end the subscription, or no card would come again until a restart.
                trace($"hosted questions: a set could not be applied: {e.GetType().Name}");
            }
        }));
        subscriptions.Add(link.FromServer.Of<HostedAnswered>().ObserveOn(ui).Subscribe(m =>
        {
            var (server, refused) = m;
            if (!answered.TryGetValue(refused.Id, out var sent)) return;
            var task = sent.Task;
            var machine = link.Servers.Find(server).Match(s => s.Status.PeerMachine ?? "the server", () => "the server");
            tasks.Note(task, $"Your answer on this PC did not reach the session on {machine}: {refused.Error}")
                .TapError(e => trace($"hosted questions: no note on {task}: {e}"));
        }));
    }

    // Whether the server is connected and takes this PC's answers.
    static bool Connected(ServerLink server) => server.Offers(LinkFeatures.HostedPermission);

    // The paired server the session runs on (its entries carry that server's id), while that server's status carries its
    // id. The id is known from the pairing even while the server is away, but before several servers it came only from a
    // live Welcome, so a session counted as on the paired server only while connected; PeerId keeps exactly that.
    Maybe<ServerLink> ServerOf(string sessionId) =>
        tasks.HostOf(sessionId).Bind(host => link.Servers.Find(host)).Where(s => s.Status.PeerId == s.Id);

    /// <summary>
    /// Whether a hosted session's server relays its permission questions now, so its dialog's question may lead to the
    /// task's page (TaskSessionCommands.CardsRelayed): the server is connected, takes answers, and its latest rows say its
    /// permission card is in effect. UI thread.
    /// </summary>
    public bool CardsRelayed(string sessionId) =>
        ServerOf(sessionId).Match(s => Connected(s) && rowsRelay.GetValueOrDefault(s.Id, false), () => false);

    /// <summary>
    /// Whether a hosted session's card may still be on its way (TaskSessionCommands.CardsUnsettled, R4): its server is not
    /// known NOT to relay cards, and no set has been applied on the current connection (none since this PC started, or the
    /// link is still coming back). UI thread.
    /// </summary>
    // Only a session still live on an open task (TaskBoard.TaskOf): HostOf also knows sessions long ended, and a task that
    // once had one must not keep an orphaned question page-led while the server stays away (the review of the code).
    public bool CardsUnsettled(string sessionId) =>
        ServerOf(sessionId).Match(
            s => tasks.Board.TaskOf(sessionId).HasValue
                && rowsRelay.GetValueOrDefault(s.Id, true)
                && (s.Status.State != LinkState.Connected || s.Status.PeerFeatures.Contains(LinkFeatures.HostedPermission))
                && (!lastSeq.ContainsKey(s.Id) || s.Status.State != LinkState.Connected),
            () => false);

    /// <summary>
    /// A click on a copy (TasksBoard's answer methods): refused with the card left when the server is not connected or
    /// <paramref name="check"/> (the desk's rule for that kind of answer) refuses it; otherwise the copy is taken off and
    /// <paramref name="answer"/> (made for the server's question id) is sent. A send that fails puts the copy back. UI thread.
    /// </summary>
    public Result Answer(string slot, Func<PermissionRequest, Result> check, bool onCard, Func<Guid, HostedAnswer> answer)
    {
        // The copy's server: the one whose set put it on the desk. A slot that holds no copy goes on to TakeCopy, which
        // says the question has ended.
        var host = desk.All.FirstOrDefault(p => p.Slot == slot && p.IsCopy)?.Host;
        var server = host is { } id ? link.Servers.Find(id) : Maybe<ServerLink>.None;
        if (host is not null && !server.Match(Connected, () => false))
            return Result.Failure($"{(server.HasValue ? server.Value.Status.PeerMachine : null) ?? "The server"} that runs this session is not connected; the question waits for it.");
        return desk.TakeCopy(slot, check, onCard)
            .Tap(copy =>
            {
                var id = copy.RelayId!.Value;
                var at = DateTimeOffset.UtcNow;
                answered = answered.RemoveRange(answered.Where(a => at - a.Value.At > RememberAnswers).Select(a => a.Key));
                tasks.Board.TaskOf(copy.Request.SessionId).Tap(task => answered = answered.SetItem(id, (task.Id, at)));
                var to = copy.Host!.Value;
                inFlight = inFlight.SetItem(id, to);
                var message = answer(id);
                _ = Task.Run(async () =>
                {
                    var sent = await link.ToServer(to, message).ConfigureAwait(false);
                    if (sent.IsSuccess) return;
                    trace($"hosted questions: an answer to {id:N} was not sent: {sent.Error}");
                    ui.Schedule(() =>
                    {
                        inFlight = inFlight.Remove(id);
                        desk.PutBack(copy);
                    });
                });
            })
            .Bind(_ => Result.Success());
    }

    public void Dispose() => subscriptions.Dispose();
}
