using System.Buffers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Remote;

// Who this Deskbar is, as it tells the other end: a stable id, the machine name people recognise,
// and the app version (shown on the other side, and the first thing to check when the two disagree).
public sealed record LinkIdentity(Guid MachineId, string Machine, string AppVersion);

// What the server and the client share once a WebSocket is open: framing, the heartbeat and the
// silence watchdog. Everything here runs on the thread pool and never captures a context.
static class LinkWire
{
    // One message is one text frame of JSON. The real messages are a few hundred bytes; 64 KB is a
    // ceiling so a hostile or broken peer cannot make us buffer without limit.
    public const int MaxFrame = 64 * 1024;

    // How long the opening steps may take: the TCP connect, TLS, the HTTP upgrade and the first
    // message. A peer that stalls in any of them is not a Deskbar worth waiting for.
    public static readonly TimeSpan OpeningLimit = TimeSpan.FromSeconds(10);

    // How long a polite close may wait for the other side's close frame before the socket is cut.
    static readonly TimeSpan CloseLimit = TimeSpan.FromSeconds(2);

    // Socket-level failures that are expected on a network: the peer vanished, reset the
    // connection, timed out, or we cancelled because we are stopping. Anything else is a bug and
    // is left to the connection's own catch-all.
    public static bool IsExpected(Exception e) =>
        e is WebSocketException or IOException or SocketException or OperationCanceledException or ObjectDisposedException;

    // Sends one message as one text frame. A broken socket is a failure, not a throw.
    //
    // A WebSocket allows one send at a time. Each side keeps to that by construction: before a
    // conversation starts only the opening code sends, and during it only the heartbeat loop does.
    public static async Task<Result> Send(WebSocket ws, LinkMessage m, CancellationToken ct)
    {
        try
        {
            await ws.SendAsync(Encoding.UTF8.GetBytes(LinkJson.Write(m)), WebSocketMessageType.Text, true, ct)
                .ConfigureAwait(false);
            return Result.Success();
        }
        catch (Exception e) when (IsExpected(e))
        {
            return Result.Failure(e.Message);
        }
    }

    // Reads one whole text frame. A close, a binary frame, a frame over MaxFrame, a broken socket
    // and a cancellation are all failures: the caller drops the connection on any of them.
    public static async Task<Result<string>> ReceiveText(WebSocket ws, CancellationToken ct)
    {
        // One byte over the limit so "exactly MaxFrame" and "more than MaxFrame" can be told apart.
        var buffer = ArrayPool<byte>.Shared.Rent(MaxFrame + 1);
        try
        {
            var count = 0;
            while (true)
            {
                if (count > MaxFrame) return Result.Failure<string>("frame too large");
                var r = await ws.ReceiveAsync(buffer.AsMemory(count, MaxFrame + 1 - count), ct).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close) return Result.Failure<string>("closed");
                if (r.MessageType != WebSocketMessageType.Text) return Result.Failure<string>("not a text frame");
                count += r.Count;
                if (r.EndOfMessage)
                    return count > MaxFrame
                        ? Result.Failure<string>("frame too large")
                        : Result.Success(Encoding.UTF8.GetString(buffer, 0, count));
            }
        }
        catch (Exception e) when (IsExpected(e))
        {
            return Result.Failure<string>(e.Message);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // Reads one message: a frame that is not a readable LinkMessage is a failure like a broken socket.
    public static async Task<Result<LinkMessage>> Receive(WebSocket ws, CancellationToken ct) =>
        (await ReceiveText(ws, ct).ConfigureAwait(false)).Bind(LinkJson.Read);

    // Sends a last message (a refusal, a pairing grant), then closes politely so the message is not
    // lost to a reset: closing a TCP socket with unread data in it sends RST, and the other side may
    // then drop what it had not read yet. Best effort; the caller disposes the socket either way.
    public static async Task SendAndClose(WebSocket ws, LinkMessage last, CancellationToken ct)
    {
        if ((await Send(ws, last, ct).ConfigureAwait(false)).IsFailure) return;
        await Close(ws, ct).ConfigureAwait(false);
    }

    // Our half of the close handshake, waiting at most CloseLimit for theirs.
    public static async Task Close(WebSocket ws, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(CloseLimit);
        try
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, limit.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (IsExpected(e))
        {
            // The peer went away first; nothing is left to be polite to.
        }
    }

    // An authenticated conversation: a Ping every HeartbeatEvery, and every message read calls
    // heard. It ends, and aborts the socket, when the peer closes or breaks the connection, when
    // nothing at all arrives for SilenceLimit (three missed heartbeats: the peer is asleep, gone,
    // or the network dropped without telling either side), or when ct is cancelled.
    // Never throws for network reasons; returns when the conversation is over.
    public static async Task Converse(WebSocket ws, LinkTimings timings, Action heard, CancellationToken ct)
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var beats = Heartbeats(ws, timings.HeartbeatEvery, over.Token);
        try
        {
            while (true)
            {
                // A fresh deadline per message: SilenceLimit is "nothing heard for", not "in total".
                using var silence = CancellationTokenSource.CreateLinkedTokenSource(over.Token);
                silence.CancelAfter(timings.SilenceLimit);
                var message = await Receive(ws, silence.Token).ConfigureAwait(false);
                if (message.IsFailure) return;
                heard();
            }
        }
        finally
        {
            // Stop the heartbeats and cut the socket. Abort, not a close handshake: the peer is
            // either gone already or we are stopping, and neither should wait on it.
            over.Cancel();
            ws.Abort();
            await beats.ConfigureAwait(false);
        }
    }

    // Pings until cancelled or a send fails. Never throws: a failed send means the socket is broken,
    // and the receive side of Converse notices that on its own.
    static async Task Heartbeats(WebSocket ws, TimeSpan every, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(every, ct).ConfigureAwait(false);
                if ((await Send(ws, new Ping(DateTimeOffset.UtcNow), ct).ConfigureAwait(false)).IsFailure) return;
            }
        }
        catch (OperationCanceledException)
        {
            // Converse is over.
        }
    }

    // Base64 that may be anything a peer sent: None instead of a FormatException.
    public static Maybe<byte[]> FromBase64(string text)
    {
        var buffer = new byte[text.Length];
        return Convert.TryFromBase64String(text, buffer, out var written)
            ? Maybe.From(buffer[..written])
            : Maybe<byte[]>.None;
    }
}

// The Status stream of the server or the client. Socket threads change state all the time and
// concurrently; this makes sure subscribers see statuses one at a time, in order, and that the
// last one they see is the current state, without ever calling a subscriber while a lock is held
// (a subscriber that calls back into the link, Forget from a status handler say, must not deadlock).
//
// How: Publish does not take a value, it asks for the current one through snapshot (which reads the
// owner's state under the owner's lock and returns). Only one thread publishes at a time; a Publish
// that arrives while another thread is publishing just counts itself, and the publishing thread
// loops and takes a fresh snapshot. So no change is lost and none is shown out of order.
sealed class LatestStatus(Func<LinkStatus> snapshot)
{
    readonly BehaviorSubject<LinkStatus> subject = new(snapshot());
    int pending;

    public IObservable<LinkStatus> Observable => subject.AsObservable();

    public void Publish()
    {
        if (Interlocked.Increment(ref pending) != 1) return;
        try
        {
            do subject.OnNext(snapshot());
            while (Interlocked.Decrement(ref pending) != 0);
        }
        catch
        {
            // A subscriber threw. Reset so the next Publish is not swallowed forever, then let the
            // exception go to whoever published.
            Volatile.Write(ref pending, 0);
            throw;
        }
    }

    // After the owner is disposed: subscribers waiting on a state learn there will be no more.
    public void Complete() => subject.OnCompleted();
}
