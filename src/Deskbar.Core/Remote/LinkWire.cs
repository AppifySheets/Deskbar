using System.Buffers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Remote;

// Who this Deskbar is, as it tells the other end: a stable id, the machine name people recognise,
// and the app version (shown on the other side, and the first thing to check when the two disagree).
// Features: the LinkFeatures this side has, sent in Hello or Welcome.
// Host: what the server says about its machine in its Welcome (HostInfo, LinkFeatures.HostInfo); null sends none.
public sealed record LinkIdentity(Guid MachineId, string Machine, string AppVersion)
{
    public ValueList<string> Features { get; init; } = [];
    public HostInfo? Host { get; init; }
}

// What the server and the client share once a WebSocket is open: framing, the heartbeat and the
// silence watchdog. Everything here runs on the thread pool and never captures a context.
static class LinkWire
{
    // One message is one text frame of JSON. Before a peer has proved itself (the first frame of a
    // connection, and the answer to it) a frame may be 64 KB, so an unauthenticated peer cannot make
    // us buffer much. After Welcome a frame may be 1 MB: a hosted start carries the task's brief and
    // first message, which can be long. Both are ceilings against a broken or hostile peer, not sizes
    // anything is expected to reach.
    public const int OpeningFrame = 64 * 1024;
    public const int MaxFrame = 1024 * 1024;

    // The receive buffer starts small and doubles up to the frame limit, so the common message (a
    // ping of a few dozen bytes) never rents a megabyte.
    const int FirstBuffer = 16 * 1024;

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
    // A WebSocket allows one send at a time. Before a conversation starts only the opening code
    // sends; during one, every send goes through the connection's LinkChannel, which takes turns.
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

    // Reads one whole text frame of at most limit bytes. A close, a binary frame, a frame over the
    // limit, a broken socket and a cancellation are all failures: the caller drops the connection on
    // any of them. arrived, when given, is called after every chunk: a big frame on a slow link
    // comes in many chunks, and Converse uses it to restart its silence clock, so a frame that is
    // still flowing is never taken for a peer that went quiet.
    public static async Task<Result<string>> ReceiveText(WebSocket ws, int limit, CancellationToken ct, Action? arrived = null)
    {
        // One byte over the limit so "exactly limit" and "more than limit" can be told apart.
        var cap = limit + 1;
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Min(cap, FirstBuffer));
        try
        {
            var count = 0;
            while (true)
            {
                if (count > limit) return Result.Failure<string>("frame too large");
                // Rent may hand out a bigger array than asked for: never read past cap into it.
                var room = Math.Min(buffer.Length, cap);
                if (count == room)
                {
                    // Full but still under cap (count == cap was caught above): double, up to cap.
                    var bigger = ArrayPool<byte>.Shared.Rent(Math.Min(cap, buffer.Length * 2));
                    buffer.AsSpan(0, count).CopyTo(bigger);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = bigger;
                    room = Math.Min(buffer.Length, cap);
                }
                var r = await ws.ReceiveAsync(buffer.AsMemory(count, room - count), ct).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close) return Result.Failure<string>("closed");
                if (r.MessageType != WebSocketMessageType.Text) return Result.Failure<string>("not a text frame");
                count += r.Count;
                arrived?.Invoke();
                if (r.EndOfMessage)
                    return count > limit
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

    // Reads one opening message (a first frame, or the answer to one): at most OpeningFrame, and a
    // frame that is not a readable LinkMessage is a failure like a broken socket.
    public static async Task<Result<LinkMessage>> Receive(WebSocket ws, CancellationToken ct) =>
        (await ReceiveText(ws, OpeningFrame, ct).ConfigureAwait(false)).Bind(LinkJson.Read);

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

    // An authenticated conversation: a Ping every HeartbeatEvery, every frame read calls heard, and
    // every message other than a Ping goes to received. A message of a type this build does not know
    // is skipped (it is a newer peer's), but a frame that is not a message ends the conversation.
    // It ends, and aborts the socket, when the peer closes or breaks the connection, when nothing at
    // all arrives for SilenceLimit (three missed heartbeats: the peer is asleep, gone, or the network
    // dropped without telling either side), or when ct is cancelled. The channel is closed on the
    // way out, so a send after the end fails at once instead of writing to a dead socket.
    //
    // received runs on this receive loop. Whoever handles a message must hand it off at once (to the
    // dispatcher, to a task): while it runs nothing is read, and a handler that blocks for
    // SilenceLimit gets the link dropped. A handler that throws loses that one message only.
    //
    // Never throws for network reasons; returns when the conversation is over.
    public static async Task Converse(LinkChannel channel, LinkTimings timings, Action heard, Action<LinkMessage> received, CancellationToken ct)
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var beats = Heartbeats(channel, timings.HeartbeatEvery, over.Token);
        try
        {
            while (true)
            {
                // A fresh deadline per message, and again per chunk of it: SilenceLimit is "nothing
                // heard for", not "in total", and a 1 MB frame on a slow link may take longer than
                // that to arrive whole.
                using var silence = CancellationTokenSource.CreateLinkedTokenSource(over.Token);
                silence.CancelAfter(timings.SilenceLimit);
                var text = await ReceiveText(channel.Socket, MaxFrame, silence.Token, () => silence.CancelAfter(timings.SilenceLimit))
                    .ConfigureAwait(false);
                if (text.IsFailure) return;
                heard();
                var message = LinkJson.ReadAny(text.Value);
                if (message.IsFailure) return;
                if (message.Value.TryGetValue(out var m) && m is not Ping) Deliver(received, m);
            }
        }
        finally
        {
            // Stop the heartbeats and cut the socket. Abort, not a close handshake: the peer is
            // either gone already or we are stopping, and neither should wait on it.
            channel.Close();
            over.Cancel();
            channel.Socket.Abort();
            await beats.ConfigureAwait(false);
        }
    }

    // One message to the handler. Its exception must not end the link: the link is shared by every
    // feature, and one feature's bug is no reason to drop the others. Core has no log, so the
    // handler's own code is where a failure has to be reported.
    static void Deliver(Action<LinkMessage> received, LinkMessage m)
    {
        try
        {
            received(m);
        }
        catch (Exception)
        {
            // Dropped: see above.
        }
    }

    // Pings until cancelled or a send fails. Never throws: a failed send means the socket is broken,
    // and the receive side of Converse notices that on its own.
    static async Task Heartbeats(LinkChannel channel, TimeSpan every, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(every, ct).ConfigureAwait(false);
                if ((await channel.Send(new Ping(DateTimeOffset.UtcNow), ct).ConfigureAwait(false)).IsFailure) return;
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

// The sending side of one authenticated connection. A WebSocket allows one send at a time, and once
// the link carries app messages there are several senders (the heartbeat, and whichever feature has
// something to say), so every send during a conversation goes through here and waits its turn.
// Close makes every later send fail with "not connected" without touching the socket.
sealed class LinkChannel(WebSocket socket)
{
    static readonly Result NotConnected = Result.Failure("not connected");

    readonly SemaphoreSlim turn = new(1, 1);
    int closed;

    public WebSocket Socket => socket;

    public async Task<Result> Send(LinkMessage m, CancellationToken ct)
    {
        if (Volatile.Read(ref closed) == 1) return NotConnected;
        try
        {
            await turn.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return NotConnected;
        }
        try
        {
            // Checked again: the conversation may have ended while this send waited for its turn.
            return Volatile.Read(ref closed) == 1 ? NotConnected : await LinkWire.Send(socket, m, ct).ConfigureAwait(false);
        }
        finally
        {
            turn.Release();
        }
    }

    // The semaphore is not disposed: a send may still be waiting on it, and a disposed semaphore
    // throws where a failure is expected. It holds no OS handle until AvailableWaitHandle is read.
    public void Close() => Volatile.Write(ref closed, 1);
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
