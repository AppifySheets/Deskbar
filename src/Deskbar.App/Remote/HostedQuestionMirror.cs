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
    // UI thread only: the last set's number on this connection (-1: none yet), whether the server's latest rows say it
    // relays cards (None until the first rows), and the task each answer sent was for, so a refusal can be noted there.
    long lastSeq = -1;
    Maybe<bool> rowsRelay = Maybe<bool>.None;
    // Each answer's task and when it was sent (pruned after RememberAnswers), and the questions answered here that the
    // server's sets still list: a set made just before the answer reached the server would otherwise put the card back
    // for a moment, and a second click would then be refused (the review of the code).
    ImmutableDictionary<Guid, (Guid Task, DateTimeOffset At)> answered = ImmutableDictionary<Guid, (Guid, DateTimeOffset)>.Empty;
    ImmutableHashSet<Guid> inFlight = ImmutableHashSet<Guid>.Empty;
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

        // A new connection: its sets count from scratch, and the copies are unsettled until its first set.
        subscriptions.Add(link.Changed.StartWith(Unit.Default)
            .Select(_ => link.Client.State == LinkState.Connected)
            .DistinctUntilChanged()
            .Where(up => up)
            .ObserveOn(ui)
            .Subscribe(_ => lastSeq = -1));
        subscriptions.Add(link.FromServer.OfType<HostedRows>().ObserveOn(ui).Subscribe(rows => rowsRelay = rows.RelaysCards));
        subscriptions.Add(link.FromServer.OfType<HostedQuestions>().ObserveOn(ui).Subscribe(set =>
        {
            if (set.Seq <= lastSeq || link.Client.PeerId is not { } server) return;
            lastSeq = set.Seq;
            // An answered question stays off until a set no longer lists it.
            inFlight = inFlight.Intersect(set.Questions.Select(q => q.Id));
            try
            {
                apply(server, set.Questions.Where(q => !inFlight.Contains(q.Id)).ToList());
            }
            catch (Exception e)
            {
                // Not expected; one bad set must not end the subscription, or no card would come again until a restart.
                trace($"hosted questions: a set could not be applied: {e.GetType().Name}");
            }
        }));
        subscriptions.Add(link.FromServer.OfType<HostedAnswered>().ObserveOn(ui).Subscribe(refused =>
        {
            if (!answered.TryGetValue(refused.Id, out var sent)) return;
            var task = sent.Task;
            var machine = link.Client.PeerMachine ?? "the server";
            tasks.Note(task, $"Your answer on this PC did not reach the session on {machine}: {refused.Error}")
                .TapError(e => trace($"hosted questions: no note on {task}: {e}"));
        }));
    }

    // Whether the paired server is connected and takes this PC's answers.
    bool Connected => link.Client.State == LinkState.Connected && link.Client.PeerFeatures.Contains(LinkFeatures.HostedPermission);

    // Whether the session runs on the paired server (its entries carry that server's id).
    bool OnPairedServer(string sessionId) =>
        link.Client.PeerId is { } server && tasks.HostOf(sessionId).Map(h => h == server).GetValueOrDefault(false);

    /// <summary>
    /// Whether a hosted session's server relays its permission questions now, so its dialog's question may lead to the
    /// task's page (TaskSessionCommands.CardsRelayed): the server is connected, takes answers, and its latest rows say its
    /// permission card is in effect. UI thread.
    /// </summary>
    public bool CardsRelayed(string sessionId) => Connected && rowsRelay.GetValueOrDefault(false) && OnPairedServer(sessionId);

    /// <summary>
    /// Whether a hosted session's card may still be on its way (TaskSessionCommands.CardsUnsettled, R4): its server is not
    /// known NOT to relay cards, and no set has been applied on the current connection (none since this PC started, or the
    /// link is still coming back). UI thread.
    /// </summary>
    // Only a session still live on an open task (TaskBoard.TaskOf): HostOf also knows sessions long ended, and a task that
    // once had one must not keep an orphaned question page-led while the server stays away (the review of the code).
    public bool CardsUnsettled(string sessionId) =>
        OnPairedServer(sessionId)
        && tasks.Board.TaskOf(sessionId).HasValue
        && rowsRelay.GetValueOrDefault(true)
        && (link.Client.State != LinkState.Connected || link.Client.PeerFeatures.Contains(LinkFeatures.HostedPermission))
        && (lastSeq < 0 || link.Client.State != LinkState.Connected);

    /// <summary>
    /// A click on a copy (TasksBoard's answer methods): refused with the card left when the server is not connected or
    /// <paramref name="check"/> (the desk's rule for that kind of answer) refuses it; otherwise the copy is taken off and
    /// <paramref name="answer"/> (made for the server's question id) is sent. A send that fails puts the copy back. UI thread.
    /// </summary>
    public Result Answer(string slot, Func<PermissionRequest, Result> check, bool onCard, Func<Guid, HostedAnswer> answer)
    {
        if (!Connected)
            return Result.Failure($"{link.Client.PeerMachine ?? "The server"} that runs this session is not connected; the question waits for it.");
        return desk.TakeCopy(slot, check, onCard)
            .Tap(copy =>
            {
                var id = copy.RelayId!.Value;
                var at = DateTimeOffset.UtcNow;
                answered = answered.RemoveRange(answered.Where(a => at - a.Value.At > RememberAnswers).Select(a => a.Key));
                tasks.Board.TaskOf(copy.Request.SessionId).Tap(task => answered = answered.SetItem(id, (task.Id, at)));
                inFlight = inFlight.Add(id);
                var message = answer(id);
                _ = Task.Run(async () =>
                {
                    var sent = await link.ToServer(message).ConfigureAwait(false);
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
