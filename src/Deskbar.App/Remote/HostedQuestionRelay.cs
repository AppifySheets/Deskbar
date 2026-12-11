using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using CSharpFunctionalExtensions;
using Deskbar.Core;
using Deskbar.Core.Domain;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.App.Remote;

// THE SERVER RELAYS A HOSTED SESSION'S PERMISSION QUESTIONS (plan docs/superpowers/plans/2026-12-11-hosted-permission-
// cards.md). A session this PC runs for the paired client asks its permissions here: its hook script registers with this
// PC's desk, which keeps the slot and the code and marks the question with a RelayId (RemoteControl.Relayed). This class
// sends the client the set of those questions, so the client's task page shows each as a card, and applies the client's
// click to the slot through the desk's own answer methods.
//
// THE SET, NOT EVENTS (R2). Every HostedQuestions message carries every relayed question, so a lost message or a client
// restart is mended by the next one. It goes:
//   * when the relayed questions change (the desk's Changed; a set with the same questions is not sent again),
//   * on every new connection of a client that takes questions, even an empty set, so the client knows its copies are
//     settled for that connection (R4),
//   * after every answer the client sends, refused or not, so the client's copies match again,
//   * every ResendEvery while any question is relayed, so nothing depends on one message getting through.
// Seq rises with every set, and the sends run one after another (one queue), so the client can drop an older set.
//
// THE ANSWER. The client sends the decision (HostedAnswer), never a code or a line: the desk builds the line from this
// PC's own request, under the same rules a local click meets, and writes the slot. A refusal is told back (HostedAnswered)
// so the client can say on the task that the click did not count. Nothing of a request or an answer is traced.
//
// Threads: the desk lives on the UI thread, so every look at it and every answer runs there (`ui`); the sends run on the
// pool through the queue.
public sealed class HostedQuestionRelay : IDisposable
{
    static readonly TimeSpan ResendEvery = TimeSpan.FromSeconds(20);

    readonly PermissionDesk desk;
    readonly IRemoteLink link;
    readonly Func<string, Maybe<Guid>> taskOf;
    readonly Action<string> trace;
    readonly CompositeDisposable subscriptions = new();
    readonly Subject<HostedQuestions> outgoing = new();
    // UI thread only: the questions in the last set sent on this connection, and the set's number.
    string lastSent = "";
    long seq;

    /// <param name="taskOf">The client's task a hosted session works for (RemoteHosting.TaskOfSession).</param>
    /// <param name="permissionsOn">This PC's permission setting in effect: when it goes off, the relayed questions go too.</param>
    public HostedQuestionRelay(PermissionDesk desk, IRemoteLink link, Func<string, Maybe<Guid>> taskOf, IObservable<bool> permissionsOn,
        IScheduler ui, Action<string> trace)
    {
        this.desk = desk;
        this.link = link;
        this.taskOf = taskOf;
        this.trace = trace;

        // One send at a time, in the order the sets were made.
        subscriptions.Add(outgoing
            .Select(set => Observable.FromAsync(() => link.ToClient(set)))
            .Concat()
            .Subscribe(sent => { if (sent.IsFailure) trace($"hosted questions: a set was not sent: {sent.Error}"); },
                e => trace($"hosted questions: the send queue stopped: {e}")));

        subscriptions.Add(Observable.FromEvent(h => desk.Changed += h, h => desk.Changed -= h)
            .ObserveOn(ui)
            .Subscribe(_ => Send(force: false)));
        subscriptions.Add(link.Changed.StartWith(Unit.Default)
            .Select(_ => Takes())
            .DistinctUntilChanged()
            .Where(up => up)
            .ObserveOn(ui)
            .Subscribe(_ =>
            {
                lastSent = "";
                Send(force: true);
            }));
        subscriptions.Add(Observable.Interval(ResendEvery, ui).Subscribe(_ =>
        {
            if (desk.Relayed.Count > 0) Send(force: true);
        }));
        subscriptions.Add(link.FromClient.OfType<HostedAnswer>().ObserveOn(ui).Subscribe(Apply));
        subscriptions.Add(permissionsOn.DistinctUntilChanged().Where(on => !on).ObserveOn(ui).Subscribe(_ => desk.ReleaseRelayed()));
    }

    // Whether the connected client takes a hosted session's questions.
    bool Takes() => link.Server.State == LinkState.Connected && link.Server.PeerFeatures.Contains(LinkFeatures.HostedPermission);

    // On the UI thread: the set as it is now, queued when it differs from the last one sent, or always when forced.
    void Send(bool force)
    {
        if (!Takes()) return;
        var (questions, left) = HostedQuestionSet.Of(desk.Relayed, taskOf, DateTimeOffset.UtcNow);
        left.ToList().ForEach(id => trace($"hosted questions: {id:N} is too big for the link; its session's terminal asks"));
        var key = string.Join(',', questions.Select(q => q.Id.ToString("N")));
        if (!force && key == lastSent) return;
        lastSent = key;
        outgoing.OnNext(new HostedQuestions(++seq, questions.ToValueList()));
    }

    // On the UI thread: the client's click written into the question's slot by the desk method of its kind. Only a question
    // this PC relays can be answered so (SlotOfRelay finds no other), and only while its session is still on a hosted record.
    void Apply(HostedAnswer answer)
    {
        var applied = desk.SlotOfRelay(answer.Id)
            .ToResult("The question has ended on the server.")
            .Ensure(slot => desk.Relayed.Any(p => p.Slot == slot && taskOf(p.Request.SessionId).HasValue),
                "The session is no longer one the server runs for this PC.")
            .Bind(slot => AnswerSlot(slot, answer));
        if (applied.IsFailure)
        {
            trace($"hosted questions: an answer to {answer.Id:N} was refused");
            _ = Task.Run(async () =>
            {
                var sent = await link.ToClient(new HostedAnswered(answer.Id, applied.Error)).ConfigureAwait(false);
                if (sent.IsFailure) trace($"hosted questions: the refusal of {answer.Id:N} was not sent: {sent.Error}");
            });
        }
        Send(force: true);
    }

    Result AnswerSlot(string slot, HostedAnswer answer) =>
        answer.Kind switch
        {
            HostedAnswerKind.Decision => Parsed<PermissionDecision>(answer.Decision).Bind(decision => desk.Answer(slot, decision)),
            HostedAnswerKind.Suggestion => desk.AnswerSuggestion(slot, answer.Index),
            HostedAnswerKind.Dialog => desk.AnswerDialog(slot, answer.Picks
                .GroupBy(p => p.Question, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Last().Answer, StringComparer.Ordinal)),
            HostedAnswerKind.Plan => Parsed<PlanDecision>(answer.Decision).Bind(decision => desk.AnswerPlan(slot, decision, answer.Note)),
            _ => Result.Failure($"This PC does not know the answer kind \"{answer.Kind}\"."),
        };

    // A decision by its name only: a number, or a name this build does not define, is refused rather than cast.
    static Result<T> Parsed<T>(string name) where T : struct, Enum =>
        Enum.GetNames<T>().Contains(name, StringComparer.Ordinal)
            ? Result.Success(Enum.Parse<T>(name))
            : Result.Failure<T>($"This PC does not know the decision \"{name}\".");

    public void Dispose()
    {
        subscriptions.Dispose();
        outgoing.Dispose();
    }
}
