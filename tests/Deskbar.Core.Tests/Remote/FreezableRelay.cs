using System.Net;
using System.Net.Sockets;

namespace Deskbar.Core.Tests.Remote;

// A loopback TCP relay that stands for the network between client and server. Freeze makes it
// stop forwarding while it keeps every socket open and keeps reading, which is what a sleeping
// server or a pulled cable looks like from the other end: no close, no reset, just nothing.
// Thaw forwards again, including what was held back and connections that arrived while frozen.
sealed class FreezableRelay : IAsyncDisposable
{
    readonly TcpListener listener = new(IPAddress.Loopback, 0);
    readonly int target;
    readonly CancellationTokenSource stop = new();
    readonly List<TcpClient> sockets = [];
    readonly List<Task> pumps = [];
    readonly Task accepting;

    // Completed while the relay flows; a fresh, uncompleted one while it is frozen.
    TaskCompletionSource flowing = Flowing();

    public FreezableRelay(int targetPort)
    {
        target = targetPort;
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        accepting = Task.Run(Accept);
    }

    public int Port { get; }

    public void Freeze() => Volatile.Write(ref flowing, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    public void Thaw() => Volatile.Read(ref flowing).TrySetResult();

    static TaskCompletionSource Flowing()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        done.SetResult();
        return done;
    }

    async Task Accept()
    {
        try
        {
            while (true)
            {
                var inbound = await listener.AcceptTcpClientAsync(stop.Token);
                var outbound = new TcpClient();
                await outbound.ConnectAsync(IPAddress.Loopback, target, stop.Token);
                lock (sockets)
                {
                    sockets.Add(inbound);
                    sockets.Add(outbound);
                    pumps.Add(Pump(inbound.GetStream(), outbound.GetStream()));
                    pumps.Add(Pump(outbound.GetStream(), inbound.GetStream()));
                }
            }
        }
        catch (Exception) when (stop.IsCancellationRequested)
        {
        }
    }

    // Reads always; writes only while flowing, waiting (with the bytes in hand) while frozen.
    async Task Pump(NetworkStream from, NetworkStream to)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                var n = await from.ReadAsync(buffer, stop.Token);
                if (n == 0) return;
                await Volatile.Read(ref flowing).Task.WaitAsync(stop.Token);
                await to.WriteAsync(buffer.AsMemory(0, n), stop.Token);
            }
        }
        catch (Exception)
        {
            // One side went away or the relay is stopping; this direction is done.
        }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        listener.Stop();
        Task[] all;
        lock (sockets)
        {
            sockets.ForEach(s => s.Dispose());
            all = [.. pumps, accepting];
        }
        await Task.WhenAll(all);
        stop.Dispose();
    }
}
