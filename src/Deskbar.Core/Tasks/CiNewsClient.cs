using System.Net.WebSockets;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// KEEPS THE CONNECTION TO THE RELAY'S CI NEWS (Deskbar task 4c8b43d7; the relay side is relay/src/ci.js and hub.js).
//
// One WebSocket to wss://report.deskbar.app/v1/ci, opened with the user's own GitHub token (gh auth token) as a Bearer
// header. The relay checks that token with GitHub, keeps only the login and the organisations it belongs to, and from
// then on sends a summary of every finished CI run in those organisations' repositories, which GitHub's organisation
// webhook delivered to it. Every message read here is published on News; RepoWatchPoll.Heard turns it into an early
// look. Nothing else depends on it: while it is down, signed out, refused or switched off, the minute poll alone runs,
// exactly as before this class existed.
//
// LIFETIME: Start runs one loop on the thread pool until Dispose. Each round asks `enabled` (ClaudeTasksInEffect in the
// app: a PC that does not keep tasks sends no token anywhere), then the token, then connects and reads until the socket
// drops. A round that never connected waits longer before the next (5 s doubling to 5 minutes), so a relay that is down
// or a token it refuses is not hammered; a round that did connect retries after 5 s, which is how the relay's 4001
// ("check again", sent after twelve hours) becomes a quick reconnect with a fresh check.
//
// LIVENESS: the app sends a text "ping" every 30 s and the relay's runtime answers "pong" without waking the hub
// (hub.js). A read that hears nothing at all for 75 s means the path is dead (a sleeping PC, a NAT that dropped it), and
// the socket is aborted and reconnected, instead of trusting a TCP connection that may never say it is gone.
public sealed class CiNewsClient : IDisposable
{
    /// <summary>The relay's CI news endpoint.</summary>
    public static readonly Uri Relay = new("wss://report.deskbar.app/v1/ci");

    static readonly TimeSpan PingEvery = TimeSpan.FromSeconds(30);
    static readonly TimeSpan Silence = TimeSpan.FromSeconds(75);
    static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(5);
    static readonly TimeSpan LastRetry = TimeSpan.FromMinutes(5);
    static readonly TimeSpan Idle = TimeSpan.FromMinutes(1);
    // A summary is a few hundred bytes; anything past this is not one, and the socket is dropped rather than buffered.
    const int MessageLimit = 64 * 1024;

    readonly Func<Task<Result<string>>> token;
    readonly Func<bool> enabled;
    readonly string userAgent;
    readonly Uri relay;
    readonly Action<string>? trace;
    readonly Subject<CiNews> news = new();
    readonly CancellationTokenSource stop = new();

    // The last failure traced, so a failure that repeats every round is written once, not every five minutes.
    string lastTraced = "";

    /// <param name="token">The user's GitHub token (GitHubCli.Token: gh auth token); a failure when gh is missing or signed out.</param>
    /// <param name="enabled">Whether to connect at all; asked before every round and every 30 s while connected.</param>
    /// <param name="userAgent">"Deskbar/&lt;version&gt;": the relay turns away anything else.</param>
    public CiNewsClient(Func<Task<Result<string>>> token, Func<bool> enabled, string userAgent, Action<string>? trace = null, Uri? relay = null)
    {
        this.token = token;
        this.enabled = enabled;
        this.userAgent = userAgent;
        this.trace = trace;
        this.relay = relay ?? Relay;
    }

    /// <summary>Every finished run the relay tells of, on a thread-pool thread: observe it on the thread that needs it.</summary>
    public IObservable<CiNews> News => news.AsObservable();

    /// <summary>Starts the loop; it runs until Dispose.</summary>
    public void Start() => _ = Task.Run(() => Loop(stop.Token));

    async Task Loop(CancellationToken cancel)
    {
        var retry = FirstRetry;
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                if (!enabled())
                {
                    await Task.Delay(Idle, cancel);
                    continue;
                }
                var connected = await (await token())
                    .TapError(error => Trace($"ci news: no GitHub token ({error}); the minute poll carries on alone"))
                    .Match(value => Session(value, cancel), _ => Task.FromResult(false));
                retry = connected ? FirstRetry : Min(retry * 2, LastRetry);
                await Task.Delay(connected ? FirstRetry : retry, cancel);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // Nothing here may end the loop: a bug in one round must not switch the news off until a restart.
                Trace($"ci news: round failed: {e.Message}");
                await Task.Delay(LastRetry, cancel).ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }
    }

    // One connection, from connect to drop. True when it connected, whatever ended it.
    async Task<bool> Session(string githubToken, CancellationToken cancel)
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {githubToken}");
        socket.Options.SetRequestHeader("User-Agent", userAgent);
        try
        {
            await socket.ConnectAsync(relay, cancel);
        }
        catch (WebSocketException e)
        {
            // The relay answers a refused token 401 and a missing route 404; both land here, before any news.
            Trace($"ci news: could not connect to {relay.Host}: {e.Message}");
            return false;
        }

        using var session = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var pings = Ping(socket, session.Token);
        try
        {
            await Read(socket, session.Token);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException && !cancel.IsCancellationRequested)
        {
            Trace($"ci news: connection dropped: {e.Message}");
        }
        finally
        {
            session.Cancel();
            await pings.ContinueWith(_ => { }, TaskScheduler.Default);
        }
        return true;
    }

    // Reads until the relay closes the socket. Each read is bounded by Silence (see LIVENESS above).
    async Task Read(ClientWebSocket socket, CancellationToken cancel)
    {
        var buffer = new byte[8 * 1024];
        var message = new MemoryStream();
        while (socket.State == WebSocketState.Open)
        {
            using var quiet = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            quiet.CancelAfter(Silence);
            var received = await socket.ReceiveAsync(buffer, quiet.Token);
            if (received.MessageType == WebSocketMessageType.Close)
            {
                Trace($"ci news: the relay closed the connection ({received.CloseStatus} {received.CloseStatusDescription})");
                return;
            }
            message.Write(buffer, 0, received.Count);
            if (message.Length > MessageLimit)
            {
                socket.Abort();
                Trace("ci news: a message over 64 KB, dropped the connection");
                return;
            }
            if (!received.EndOfMessage) continue;
            var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            message.SetLength(0);
            Heard(text);
        }
    }

    // A summary goes to News; the relay's hello is traced once per connection; "pong" only proves the path is alive.
    void Heard(string text)
    {
        if (text == "pong") return;
        // The hello is told apart by parsing (CiNews.IsHello), not by a substring: a branch named "hello" is news.
        if (CiNews.IsHello(text))
        {
            lastTraced = "";
            trace?.Invoke($"ci news: connected to {relay.Host}: {text}");
            return;
        }
        CiNews.Parse(text).Tap(news.OnNext);
    }

    // "ping" every 30 s while the socket is open; when `enabled` turns false the socket is closed, and the loop then idles.
    async Task Ping(ClientWebSocket socket, CancellationToken cancel)
    {
        var ping = Encoding.UTF8.GetBytes("ping");
        while (!cancel.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            await Task.Delay(PingEvery, cancel);
            if (!enabled())
            {
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "switched off", cancel);
                return;
            }
            await socket.SendAsync(ping, WebSocketMessageType.Text, true, cancel);
        }
    }

    void Trace(string line)
    {
        if (line == lastTraced) return;
        lastTraced = line;
        trace?.Invoke(line);
    }

    static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    public void Dispose()
    {
        stop.Cancel();
        news.OnCompleted();
    }
}
