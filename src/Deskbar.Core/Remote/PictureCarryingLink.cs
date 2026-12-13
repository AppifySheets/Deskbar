using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Remote;

// THE CLIENT'S HALF OF TASK PICTURES FOR A HOSTED SESSION (HostedPictures has the whole story).
//
// A decorator on the app's link, handed to the parts that send messages a picture can be named in (HostedStarts,
// HostedCallRunner, HostedActSender), so none of them has to know about pictures: ToServer of a StartHosted, HostedAct,
// HostedTask or ProxyReply to a server that listed LinkFeatures.TaskPictures first sends every picture of this PC's state
// folder the message names and the server has not had from it yet, chunk by chunk, each answered, and only then the
// message. Every other member is the inner link's.
//
// Each picture goes once per server while that server stays connected: the uploads are kept as tasks by (server, picture),
// so two messages naming one picture share its single upload, and a server that drops off the link (it may have restarted
// from a backup, or be another install) forgets them, so the next message sends them again. A failed upload is forgotten at
// once, so the next message tries again; the message itself still goes, naming this PC's path, which is no worse than before.
public sealed class PictureCarryingLink : IRemoteLink, IDisposable
{
    // How long one chunk may wait for its answer before the upload is given up (and the message goes without it).
    public static readonly TimeSpan ChunkWithin = TimeSpan.FromSeconds(30);

    readonly IRemoteLink inner;
    readonly string stateFolder;
    readonly Action<string> trace;
    readonly IDisposable subscriptions;
    // Uploads by server and relative path, started or done: a done one is a picture the server holds.
    ImmutableDictionary<(Guid Server, string Relative), Task<bool>> uploads = ImmutableDictionary<(Guid, string), Task<bool>>.Empty;
    // Chunks waiting for their answer, by the transfer's id.
    ImmutableDictionary<Guid, TaskCompletionSource<TaskPicturePutDone>> waiting = ImmutableDictionary<Guid, TaskCompletionSource<TaskPicturePutDone>>.Empty;

    /// <param name="inner">The app's link.</param>
    /// <param name="stateFolder">This PC's state folder, the parent of task-images (the root the texts' paths start with).</param>
    /// <param name="trace">The click trace's writer.</param>
    public PictureCarryingLink(IRemoteLink inner, string stateFolder, Action<string> trace)
    {
        this.inner = inner;
        this.stateFolder = stateFolder;
        this.trace = trace;
        subscriptions = new System.Reactive.Disposables.CompositeDisposable(
            // An answer finds its chunk; a late one (given up on) finds nothing and is dropped.
            inner.FromServer.Of<TaskPicturePutDone>().Subscribe(m =>
            {
                if (waiting.TryGetValue(m.Message.Put, out var chunk)) chunk.TrySetResult(m.Message);
            }),
            // A server off the link forgets what it was sent (see the header).
            inner.Changed.Subscribe(_ => ForgetDisconnected()));
    }

    public async Task<Result> ToServer(Guid server, LinkMessage message)
    {
        if (HostedPictures.CarriedTexts(message) is { Count: > 0 } texts && Offers(server))
        {
            var named = texts.SelectMany(text => HostedPictures.Named(text, stateFolder)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (named.Count > 0) await Task.WhenAll(named.Select(relative => Upload(server, relative))).ConfigureAwait(false);
        }
        return await inner.ToServer(server, message).ConfigureAwait(false);
    }

    bool Offers(Guid server) => inner.Servers.FirstOrDefault(s => s.Id == server) is { } link && link.Offers(LinkFeatures.TaskPictures);

    // The picture's upload to the server, the one already under way or done if there is one. A failed one is dropped from
    // the map so the next message tries again.
    Task<bool> Upload(Guid server, string relative)
    {
        var key = (server, relative.ToLowerInvariant());
        var fresh = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var current = ImmutableInterlocked.GetOrAdd(ref uploads, key, fresh.Task);
        if (current != fresh.Task) return current;
        _ = Task.Run(async () =>
        {
            var sent = await Send(server, relative).ConfigureAwait(false);
            if (sent.IsFailure)
            {
                trace($"task pictures: {relative} not carried to {server:N}: {sent.Error}");
                ImmutableInterlocked.TryRemove(ref uploads, key, out _);
            }
            fresh.TrySetResult(sent.IsSuccess);
        });
        return fresh.Task;
    }

    // The picture in chunks, one in flight, each answered before the next. Read off the caller's thread, a chunk at a time.
    async Task<Result> Send(Guid server, string relative)
    {
        var path = Path.Combine([stateFolder, .. relative.Split('/')]);
        if (!File.Exists(path)) return Result.Failure("no such file here");
        var length = new FileInfo(path).Length;
        if (length > HostedPictures.MaxBytes) return Result.Failure($"{length} bytes, over the {HostedPictures.MaxBytes} carried");
        var put = Guid.NewGuid();
        foreach (var (offset, count) in SessionMove.Chunks(length))
        {
            var chunk = new TaskCompletionSource<TaskPicturePutDone>(TaskCreationOptions.RunContinuationsAsynchronously);
            ImmutableInterlocked.Update(ref waiting, all => all.SetItem(put, chunk));
            try
            {
                var data = Result.Try(() => ReadChunk(path, offset, count), e => e.Message);
                if (data.IsFailure) return Result.Failure(data.Error);
                var message = new TaskPicturePut(put, relative, stateFolder, offset, TranscriptMirror.Encode(data.Value), offset + count >= length);
                var sent = await inner.ToServer(server, message).ConfigureAwait(false);
                if (sent.IsFailure) return Result.Failure($"a chunk was not sent ({sent.Error})");
                if (await Task.WhenAny(chunk.Task, Task.Delay(ChunkWithin)).ConfigureAwait(false) != chunk.Task)
                    return Result.Failure($"no answer to a chunk within {ChunkWithin.TotalSeconds:0} seconds");
                var done = chunk.Task.Result;
                if (done.Error is { } error) return Result.Failure(error);
                if (done.Length != offset + count) return Result.Failure($"the server holds {done.Length} bytes where {offset + count} were sent");
            }
            finally
            {
                ImmutableInterlocked.Update(ref waiting, all => all.Remove(put));
            }
        }
        trace($"task pictures: {relative}, {length} bytes, carried to {server:N}");
        return Result.Success();
    }

    static byte[] ReadChunk(string path, long offset, int count)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[count];
        stream.Seek(offset, SeekOrigin.Begin);
        stream.ReadExactly(bytes);
        return bytes;
    }

    // The uploads to every server not connected now are forgotten (done ones included: see the header).
    void ForgetDisconnected()
    {
        var connected = inner.Servers.Where(s => s.Status.State == LinkState.Connected).Select(s => s.Id).ToHashSet();
        ImmutableInterlocked.Update(ref uploads, all => all.RemoveRange(all.Keys.Where(k => !connected.Contains(k.Server)).ToList()));
    }

    public void Dispose() => subscriptions.Dispose();

    // ---- everything else is the inner link's ----

    public LinkStatus Server => inner.Server;
    public IReadOnlyList<ServerLink> Servers => inner.Servers;
    public Maybe<string> PairingsProblem => inner.PairingsProblem;
    public IObservable<Unit> Changed => inner.Changed;
    public Maybe<PairAttempt> LastPair => inner.LastPair;
    public Result<(string Code, string Endpoint, DateTimeOffset Until)> NewPairingCode() => inner.NewPairingCode();
    public Result BeginPair(string endpoint, string code) => inner.BeginPair(endpoint, code);
    public Result Unpair(string server) => inner.Unpair(server);
    public Result Forget() => inner.Forget();
    public IObservable<LinkMessage> FromClient => inner.FromClient;
    public Task<Result> ToClient(LinkMessage message) => inner.ToClient(message);
    public IObservable<ServerMessage> FromServer => inner.FromServer;
}
