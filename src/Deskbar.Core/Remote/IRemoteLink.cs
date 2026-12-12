using System.Reactive;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Remote;

// What the `remote` control commands (RemoteControl.Remote.cs) and Manage need from the running link, so Core does not
// know the app's server and client objects. The app implements it (plan docs/superpowers/plans/2026-12-07-remote-sessions-link.md,
// task 7); tests hand in a fake. A machine may be server and client at once, so the two sides are separate statuses.
//
// The client side may be paired with several servers (docs/superpowers/specs/2026-12-12-server-first-placement-design.md,
// "Several servers (PR 1)"): one dialling status per server, in Servers, and every message to or from a server names it.
// The server side still accepts one client.
public interface IRemoteLink
{
    // Where the listening side stands.
    LinkStatus Server { get; }

    // Every server this PC is paired with, in the order they were first paired, each with where its dialling stands.
    // Empty when this PC is paired with none, and while the stored pairings cannot be read (PairingsProblem says why).
    // A fresh snapshot on every read; safe from any thread.
    IReadOnlyList<ServerLink> Servers { get; }

    // Why the stored pairings could not be read (a file another program holds), so no server is dialled yet; the link
    // tries again every 30 s. None once they have been read.
    Maybe<string> PairingsProblem { get; }

    // Fires whenever the server status, any server's dialling status, the list of servers, a server's load report (ServerLink.Load) or LastPair changes, so Manage and the bar redraw without polling. Notifications are
    // serialized (never two at once) but come from POOL threads, with the link's internal locks possibly held: a subscriber
    // must hop off at once with ObserveOn(dispatcher) or Dispatcher.BeginInvoke, and must never Dispatcher.Invoke (the UI
    // thread may be waiting on the very lock the notifier holds) or block. Read the statuses from the properties.
    IObservable<Unit> Changed { get; }

    // How the last attempt to pair this PC with a server ended, kept apart from Servers because a failed pairing changes
    // nothing in the link's own status (an earlier pairing keeps dialing, or the status is Refused). None until the first
    // attempt finishes.
    Maybe<PairAttempt> LastPair { get; }

    // Server side: a fresh one-use pairing code, where the other PC should dial, and when the code stops working.
    Result<(string Code, string Endpoint, DateTimeOffset Until)> NewPairingCode();

    // Client side: start pairing with the server at `endpoint` using its code. Returns once the attempt has begun; the
    // outcome, success or failure, shows in LastPair (and in Servers once paired). A server already paired (the same
    // server id) has its pairing replaced; any other server is added beside those already paired.
    Result BeginPair(string endpoint, string code);

    // Client side: drop the pairing with one server and its stored key. `server` is its machine name (any case) or its id;
    // empty means the only one, and fails, naming them, when there are several. See ServerLinks.ToUnpair.
    Result Unpair(string server);

    // Server side: forget the paired client, so it must pair again.
    Result Forget();

    // Server side: app messages from the paired client (never Ping), and a send to it. The stream survives the server
    // being rebuilt (a settings change, the Tailscale address moving): it is the host's, fed by whichever server runs.
    // Like Changed, it fires on POOL threads from the link's receive loop: hop off at once (ObserveOn the dispatcher),
    // never Invoke, never block, or the link stops reading and drops. A send fails with the reason when the role is
    // off or no client is connected; nothing is queued.
    IObservable<LinkMessage> FromClient { get; }
    Task<Result> ToClient(LinkMessage message);

    // Client side: the same, with the paired servers. Each message names the server it came from, so a reply goes back to
    // that one, and a send names the server it is for. Same threading as FromClient.
    IObservable<ServerMessage> FromServer { get; }
    Task<Result> ToServer(Guid server, LinkMessage message);
}

// One paired server as the client sees it: its id (the server's machine id, from the pairing and its Welcome), the machine
// name it gave at pairing, and where dialling it stands.
//
// The three init properties are what the client remembers of the server across a dropped link (server-first placement PR 2),
// which Status alone forgets: a redial starts from a fresh Connecting status with no LastSeen and no HostInfo.
//   Host      the HostInfo of its last Welcome; None until it connected once with the feature (read it as Windows then).
//   Load      its last HostLoad report; None until the first arrives. Kept while the link is down, so the bar can show
//             the last readings of an unreachable server.
//   LoadAt    when Load arrived, on this PC's clock (the report's At is the server's); null once a new connection
//             begins, until that connection's first report. A report older than ServerLoadViews.Stale is not current.
//   LastSeen  when it was last heard while connected; null before it ever connected. "Unreachable since" reads it.
public sealed record ServerLink(Guid Id, string Machine, LinkStatus Status)
{
    public Maybe<HostInfo> Host { get; init; }
    public Maybe<HostLoad> Load { get; init; }
    public DateTimeOffset? LoadAt { get; init; }
    public DateTimeOffset? LastSeen { get; init; }

    // Connected, and its Welcome listed the feature.
    public bool Offers(string feature) => Status.State == LinkState.Connected && Status.PeerFeatures.Contains(feature);
}

// An app message from one paired server.
public sealed record ServerMessage(Guid Server, LinkMessage Message);

public static class ServerLinks
{
    // The messages of one kind, with the server each came from.
    public static IObservable<(Guid Server, T Message)> Of<T>(this IObservable<ServerMessage> from) where T : LinkMessage =>
        from.Where(m => m.Message is T).Select(m => (m.Server, (T)m.Message));

    // The server of this id, if it is paired.
    public static Maybe<ServerLink> Find(this IReadOnlyList<ServerLink> servers, Guid id) =>
        servers.FirstOrDefault(s => s.Id == id) is { } found ? found : Maybe<ServerLink>.None;

    // Which server `remote unpair [<server>]` and Manage's Unpair mean. `server` is a machine name (any case) or a server
    // id; empty means the only one. None when there is nothing to do (empty, and no server is paired: the wanted end
    // state already holds, as unpairing an unpaired PC always did). A failure names the servers to choose from.
    public static Result<Maybe<ServerLink>> ToUnpair(IReadOnlyList<ServerLink> servers, string server)
    {
        var wanted = server.Trim();
        if (wanted.Length == 0)
            return servers switch
            {
                [] => Maybe<ServerLink>.None,
                [var only] => Maybe.From(only),
                _ => Result.Failure<Maybe<ServerLink>>($"This PC is paired with {Names(servers)}. Say which one to unpair."),
            };
        if (Guid.TryParse(wanted, out var id))
            return servers.Find(id).Match(
                s => Result.Success(Maybe.From(s)),
                () => Result.Failure<Maybe<ServerLink>>($"No paired server has the id {id}."));
        return servers.Where(s => string.Equals(s.Machine, wanted, StringComparison.OrdinalIgnoreCase)).ToList() switch
        {
            [var one] => Maybe.From(one),
            [] => Result.Failure<Maybe<ServerLink>>(servers.Count == 0
                ? $"This PC is not paired with {wanted}; it is paired with no server."
                : $"This PC is not paired with {wanted}. It is paired with {Names(servers)}."),
            var several => Result.Failure<Maybe<ServerLink>>(
                $"More than one paired server is called {wanted}. Unpair by id: {string.Join(", ", several.Select(s => s.Id))}."),
        };
    }

    static string Names(IReadOnlyList<ServerLink> servers) => string.Join(", ", servers.Select(s => s.Machine));
}

// The outcome of one pairing attempt: where it dialed, whether it worked, and the words for the person (the reason on a
// failure, "Paired with {machine}." on success), and when it finished.
public sealed record PairAttempt(string Endpoint, bool Succeeded, string Text, DateTimeOffset At);
