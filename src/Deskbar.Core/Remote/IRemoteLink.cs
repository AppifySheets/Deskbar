using System.Reactive;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Remote;

// What the `remote` control commands (RemoteControl.Remote.cs) and Manage need from the running link, so Core does not
// know the app's server and client objects. The app implements it (plan docs/superpowers/plans/2026-12-07-remote-sessions-link.md,
// task 7); tests hand in a fake. A machine may be server and client at once, so the two sides are separate statuses.
public interface IRemoteLink
{
    // Where the listening side stands, and where the dialling side does.
    LinkStatus Server { get; }
    LinkStatus Client { get; }

    // Fires whenever either status, or LastPair, changes, so Manage redraws its line without polling. Notifications are
    // serialized (never two at once) but come from POOL threads, with the link's internal locks possibly held: a subscriber
    // must hop off at once with ObserveOn(dispatcher) or Dispatcher.BeginInvoke, and must never Dispatcher.Invoke (the UI
    // thread may be waiting on the very lock the notifier holds) or block. Read the statuses from the properties.
    IObservable<Unit> Changed { get; }

    // How the last attempt to pair this PC with a server ended, kept apart from Client because a failed pairing changes
    // nothing in the link's own status (an earlier pairing keeps dialing, or the status is Refused). None until the first
    // attempt finishes.
    Maybe<PairAttempt> LastPair { get; }

    // Server side: a fresh one-use pairing code, where the other PC should dial, and when the code stops working.
    Result<(string Code, string Endpoint, DateTimeOffset Until)> NewPairingCode();

    // Client side: start pairing with the server at `endpoint` using its code. Returns once the attempt has begun; the
    // outcome, success or failure, shows in LastPair (and in Client once paired).
    Result BeginPair(string endpoint, string code);

    // Client side: drop the pairing with the server and its stored key.
    Result Unpair();

    // Server side: forget the paired client, so it must pair again.
    Result Forget();

    // Server side: app messages from the paired client (never Ping), and a send to it. The stream survives the server
    // being rebuilt (a settings change, the Tailscale address moving): it is the host's, fed by whichever server runs.
    // Like Changed, it fires on POOL threads from the link's receive loop: hop off at once (ObserveOn the dispatcher),
    // never Invoke, never block, or the link stops reading and drops. A send fails with the reason when the role is
    // off or no client is connected; nothing is queued.
    IObservable<LinkMessage> FromClient { get; }
    Task<Result> ToClient(LinkMessage message);

    // Client side: the same, with the paired server.
    IObservable<LinkMessage> FromServer { get; }
    Task<Result> ToServer(LinkMessage message);
}

// The outcome of one pairing attempt: where it dialed, whether it worked, and the words for the person (the reason on a
// failure, "Paired with {machine}." on success), and when it finished.
public sealed record PairAttempt(string Endpoint, bool Succeeded, string Text, DateTimeOffset At);
