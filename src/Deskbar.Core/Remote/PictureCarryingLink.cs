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
//
// FORGETTING MUST NOT MEAN SENDING EVERYTHING AGAIN (Deskbar task 3c74b7be). The client sends HostedTask for every hosted
// task after a reconnect, and those records name every picture of those tasks: on 2026-12-13 that was some 2,400 files and
// nearly 800 MB, all started at once after each reconnect, and the link to the server dropped while they went, which began
// the next round. So, to a server that listed LinkFeatures.TaskPictureCheck, each upload first asks whether the server
// holds the picture (TaskPictureHeld, its length and SHA-256) and sends the bytes only when it does not; and at most
// AtOnce uploads run at a time, so even a first upload of many pictures leaves the link room for everything else. Only the
// uploads for a HostedTask (the records, the bulk after a reconnect) pass that gate: a comment's, a start's or a reply's
// pictures go at once, so a comment pasted during the burst does not wait behind thousands of records' pictures (review of
// task 3c74b7be, finding 2). And an upload still waiting at the gate when its server drops off is not sent once its turn
// comes: ForgetDisconnected dropped it, and the message after the reconnect started a fresh one (finding 1).
public sealed class PictureCarryingLink : IRemoteLink, IDisposable
{
    // How long one chunk may wait for its answer before the upload is given up (and the message goes without it).
    public static readonly TimeSpan ChunkWithin = TimeSpan.FromSeconds(30);

    // How long a ProxyReply waits for its pictures before it goes anyway (review finding 2). A hook's answer has a budget of
    // a few seconds (HostedCalls), and the call runner answers one call at a time, so a picture of some megabytes must not
    // hold it: the reply goes, naming this PC's path for a picture still on its way, and the upload carries on, so the
    // next read finds it. The pictures a session reads were mostly carried earlier anyway, with the task's record
    // (HostedTask, sent whenever the task changes) and the comment that brought them (HostedAct).
    public static readonly TimeSpan ReplyWait = TimeSpan.FromSeconds(1);

    // How many pictures are checked or sent at once, to all servers together. Each is one message in flight at a time, so
    // this bounds what pictures put on the link; the rest wait their turn here.
    public const int AtOnce = 4;

    readonly IRemoteLink inner;
    readonly string stateFolder;
    readonly Action<string> trace;
    readonly IDisposable subscriptions;
    // The AtOnce gate every upload passes through (see the header).
    readonly SemaphoreSlim gate = new(AtOnce);
    // Uploads by server and relative path, started or done: a done one is a picture the server holds.
    ImmutableDictionary<(Guid Server, string Relative), Task<bool>> uploads = ImmutableDictionary<(Guid, string), Task<bool>>.Empty;
    // The last act sent to each server, so acts go in the order they were sent (review finding 4): a comment waiting for
    // its picture must not be overtaken by the Stop or End queued after it.
    ImmutableDictionary<Guid, Task<Result>> actTails = ImmutableDictionary<Guid, Task<Result>>.Empty;
    readonly object actLock = new();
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

    public Task<Result> ToServer(Guid server, LinkMessage message)
    {
        if (message is not HostedAct) return Carried(server, message);
        // Acts one after another per server, each after the previous one's send finished (whatever its outcome).
        lock (actLock)
        {
            var previous = actTails.TryGetValue(server, out var tail) ? tail : Task.FromResult(Result.Success());
            var next = previous.ContinueWith(_ => Carried(server, message), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
            actTails = actTails.SetItem(server, next);
            return next;
        }
    }

    // The message's pictures to the server first (a ProxyReply waits for them only ReplyWait), then the message.
    async Task<Result> Carried(Guid server, LinkMessage message)
    {
        if (HostedPictures.CarriedTexts(message) is { Count: > 0 } texts && Offers(server))
        {
            var named = texts.SelectMany(text => HostedPictures.Named(text, stateFolder)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (named.Count > 0)
            {
                var all = Task.WhenAll(named.Select(relative => Upload(server, relative, gated: message is HostedTask)));
                await (message is ProxyReply ? Task.WhenAny(all, Task.Delay(ReplyWait)) : (Task)all).ConfigureAwait(false);
            }
        }
        return await inner.ToServer(server, message).ConfigureAwait(false);
    }

    bool Offers(Guid server) => Offers(server, LinkFeatures.TaskPictures);

    bool Offers(Guid server, string feature) => inner.Servers.FirstOrDefault(s => s.Id == server) is { } link && link.Offers(feature);

    // The picture's upload to the server, the one already under way or done if there is one. A failed one is dropped from
    // the map so the next message tries again.
    Task<bool> Upload(Guid server, string relative, bool gated)
    {
        var key = (server, relative.ToLowerInvariant());
        var fresh = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var current = ImmutableInterlocked.GetOrAdd(ref uploads, key, fresh.Task);
        if (current != fresh.Task) return current;
        _ = Task.Run(async () =>
        {
            // Nothing may escape, or the upload's task never completes and every message naming the picture waits for it
            // (review finding 3): a picture deleted mid-way, a throwing send.
            var sent = Result.Failure("not sent");
            var entered = false;
            try
            {
                // One of AtOnce (see the header). Inside the try, so a failure here still completes the upload's task.
                if (gated)
                {
                    await gate.WaitAsync().ConfigureAwait(false);
                    entered = true;
                }
                // Forgotten while it waited (its server dropped off): the upload after the reconnect is the one that counts.
                sent = uploads.TryGetValue(key, out var stored) && stored == fresh.Task
                    ? await Send(server, relative).ConfigureAwait(false)
                    : Result.Failure("forgotten: the server dropped off before its turn");
            }
            catch (Exception e)
            {
                sent = Result.Failure(e.Message);
            }
            finally
            {
                if (entered) gate.Release();
                if (sent.IsFailure)
                {
                    trace($"task pictures: {relative} not carried to {server:N}: {sent.Error}");
                    // Only this upload: a newer one for the same picture (after a reconnect) stays (review finding 5).
                    ImmutableInterlocked.Update(ref uploads, all =>
                        all.TryGetValue(key, out var stored) && stored == fresh.Task ? all.Remove(key) : all);
                }
                fresh.TrySetResult(sent.IsSuccess);
            }
        });
        return fresh.Task;
    }

    // The picture in chunks, one in flight, each answered before the next. Read off the caller's thread, a chunk at a time.
    // To a server that answers TaskPictureHeld, nothing at all when it holds the picture already.
    async Task<Result> Send(Guid server, string relative)
    {
        var path = Path.Combine([stateFolder, .. relative.Split('/')]);
        if (!File.Exists(path)) return Result.Failure("no such file here");
        var length = new FileInfo(path).Length;
        if (length > HostedPictures.MaxBytes) return Result.Failure($"{length} bytes, over the {HostedPictures.MaxBytes} carried");
        if (Offers(server, LinkFeatures.TaskPictureCheck) && HostedPictures.Sha256Of(path) is { HasValue: true } hash)
        {
            var held = await Held(server, relative, length, hash.Value).ConfigureAwait(false);
            // A check that could not be sent or was not answered says the link is in trouble: sending megabytes into it
            // would not help, so the upload fails as a chunk would, and the next message tries again.
            if (held.IsFailure) return Result.Failure(held.Error);
            if (held.Value) return Result.Success();
        }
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

    // Whether the server holds the picture already (TaskPictureHeld), answered within ChunkWithin.
    async Task<Result<bool>> Held(Guid server, string relative, long length, string sha256)
    {
        var put = Guid.NewGuid();
        var answer = new TaskCompletionSource<TaskPicturePutDone>(TaskCreationOptions.RunContinuationsAsynchronously);
        ImmutableInterlocked.Update(ref waiting, all => all.SetItem(put, answer));
        try
        {
            var sent = await inner.ToServer(server, new TaskPictureHeld(put, relative, stateFolder, length, sha256)).ConfigureAwait(false);
            if (sent.IsFailure) return Result.Failure<bool>($"the check was not sent ({sent.Error})");
            if (await Task.WhenAny(answer.Task, Task.Delay(ChunkWithin)).ConfigureAwait(false) != answer.Task)
                return Result.Failure<bool>($"no answer to the check within {ChunkWithin.TotalSeconds:0} seconds");
            var done = answer.Task.Result;
            return done.Error is null && done.Length == length;
        }
        finally
        {
            ImmutableInterlocked.Update(ref waiting, all => all.Remove(put));
        }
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

    // The gate is not disposed: an upload still under way may release it after this, and a SemaphoreSlim without a wait
    // handle holds nothing that needs freeing.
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
