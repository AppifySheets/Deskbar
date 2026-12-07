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

    // Fires whenever either status changes, so Manage redraws its line without polling.
    IObservable<Unit> Changed { get; }

    // Server side: a fresh one-use pairing code, where the other PC should dial, and when the code stops working.
    Result<(string Code, string Endpoint, DateTimeOffset Until)> NewPairingCode();

    // Client side: start pairing with the server at `endpoint` using its code. Returns once the attempt has begun; the
    // outcome shows in Client.
    Result BeginPair(string endpoint, string code);

    // Client side: drop the pairing with the server and its stored key.
    Result Unpair();

    // Server side: forget the paired client, so it must pair again.
    Result Forget();
}
