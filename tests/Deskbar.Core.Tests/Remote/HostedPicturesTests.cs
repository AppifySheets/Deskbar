using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// Task pictures for a session on a server (HostedPictures, PictureCarryingLink): which pictures a text names in each form a
// path crosses the link in, the server's rewrite to its own copies, its staging of the chunks, and the client sending a
// message's pictures ahead of it, once per server.
public sealed class HostedPicturesTests : IDisposable
{
    readonly string temp = Path.Combine(Path.GetTempPath(), "deskbar-pictures-test-" + Guid.NewGuid().ToString("N"));
    readonly Guid task = Guid.NewGuid();
    string Client => Path.Combine(temp, "client", "Deskbar");
    string Server => Path.Combine(temp, "server", "Deskbar");
    string Relative => $"task-images/{task}/20261213-102129-543.png";
    string ClientPath => Path.Combine(Client, "task-images", task.ToString(), "20261213-102129-543.png");
    string ServerPath => Path.Combine(Server, "task-images", task.ToString(), "20261213-102129-543.png");

    public void Dispose()
    {
        if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
    }

    [Fact]
    public void A_picture_is_named_as_it_is_json_escaped_and_with_forward_slashes()
    {
        Assert.Equal([Relative], HostedPictures.Named($"![image](<{ClientPath}>)", Client));
        Assert.Equal([Relative], HostedPictures.Named($"{{\"description\":\"![image](<{ClientPath.Replace("\\", "\\\\")}>)\"}}", Client));
        Assert.Equal([Relative], HostedPictures.Named($"see file:///{ClientPath.Replace('\\', '/')} please", Client));
        // The same picture twice is one.
        Assert.Equal([Relative], HostedPictures.Named($"{ClientPath} and {ClientPath.ToUpperInvariant()}", Client));
    }

    [Fact]
    public void A_picture_in_task_shows_real_json_is_named_and_rewritten_to_valid_json()
    {
        // As `task show` prints it (RemoteControl's Web defaults): "<" and ">" written as \u003C and \u003E.
        var json = System.Text.Json.JsonSerializer.Serialize(new { description = $"look\n![image](<{ClientPath}>)" },
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Contains("\\u003C", json);
        Assert.Equal([Relative], HostedPictures.Named(json, Client));
        var rewritten = HostedPictures.Rewrite(json, Client, Server, _ => true, '\\');
        var description = System.Text.Json.JsonDocument.Parse(rewritten).RootElement.GetProperty("description").GetString();
        Assert.Equal($"look\n![image](<{ServerPath}>)", description);
    }

    [Fact]
    public void A_windows_or_a_linux_client_folder_is_matched_on_either_server()
    {
        // The pattern uses the client's folder as given, never this PC's GetFullPath, so a Linux server reads a Windows
        // client's paths and the other way round.
        var picture = $"task-images/{task}/a.png";
        Assert.Equal([picture], HostedPictures.Named($"<C:\\Users\\p\\Deskbar\\task-images\\{task}\\a.png>", @"C:\Users\p\Deskbar"));
        Assert.Equal([picture], HostedPictures.Named($"see /home/p/Deskbar/task-images/{task}/a.png", "/home/p/Deskbar"));
        Assert.Equal($"see /srv/d/task-images/{task}/a.png",
            HostedPictures.Rewrite($"see /home/p/Deskbar/task-images/{task}/a.png", "/home/p/Deskbar", "/srv/d", _ => true, '/')
                .Replace(Path.GetFullPath("/srv/d").Replace('\\', '/'), "/srv/d"));
    }

    [Fact]
    public void Nothing_outside_task_images_or_not_a_picture_is_named()
    {
        Assert.Empty(HostedPictures.Named(Path.Combine(Client, "tasks.json"), Client));
        Assert.Empty(HostedPictures.Named(Path.Combine(Client, "task-images", task.ToString(), "notes.txt"), Client));
        Assert.Empty(HostedPictures.Named(Path.Combine(Client, "task-images", "..", "secret.png"), Client));
        Assert.Empty(HostedPictures.Named(Path.Combine(temp, "elsewhere", "task-images", task.ToString(), "a.png"), Client));
        Assert.Empty(HostedPictures.Named($"task-images/{task}/a.png", Client));
    }

    [Fact]
    public void The_rewrite_points_at_the_servers_copy_in_the_form_it_found()
    {
        string Rewrite(string text) => HostedPictures.Rewrite(text, Client, Server, _ => true, '\\');

        Assert.Equal($"![image](<{ServerPath}>)", Rewrite($"![image](<{ClientPath}>)"));
        Assert.Equal($"\"{ServerPath.Replace("\\", "\\\\")}\"", Rewrite($"\"{ClientPath.Replace("\\", "\\\\")}\""));
        Assert.Equal($"file:///{ServerPath.Replace('\\', '/')}", Rewrite($"file:///{ClientPath.Replace('\\', '/')}"));
        // A server with forward slashes (a Linux host) gets them whatever the form.
        Assert.Equal($"x {Path.GetFullPath("/srv/deskbar").Replace('\\', '/')}/{Relative} y",
            HostedPictures.Rewrite($"x {ClientPath} y", Client, "/srv/deskbar", _ => true, '/'));
    }

    [Fact]
    public void A_picture_the_server_does_not_hold_keeps_the_clients_path()
    {
        var text = $"![image](<{ClientPath}>) and {Path.Combine(Client, "tasks.json")}";
        Assert.Equal(text, HostedPictures.Rewrite(text, Client, Server, _ => false, '\\'));
    }

    [Fact]
    public void Every_text_of_the_carried_messages_is_rewritten()
    {
        var named = $"<{ClientPath}>";
        var start = new StartHosted(task, "t", new HostedFolder(null, "o", null), [named], named, named);
        var rewritten = (StartHosted)HostedPictures.MapTexts(start, text => text.Replace(ClientPath, "X"));
        Assert.Equal(["<X>"], rewritten.Arguments);
        Assert.Equal("<X>", rewritten.Briefing);
        Assert.Equal("<X>", rewritten.TaskRecord);
        Assert.Equal("<X>", ((HostedAct)HostedPictures.MapTexts(new HostedAct(Guid.NewGuid(), task, "s", HostedActKind.Comment, named), t => t.Replace(ClientPath, "X"))).Text);
        Assert.Equal("<X>", ((HostedTask)HostedPictures.MapTexts(new HostedTask(task, named), t => t.Replace(ClientPath, "X"))).Record);
        Assert.Equal("<X>", ((ProxyReply)HostedPictures.MapTexts(new ProxyReply(Guid.NewGuid(), 0, named), t => t.Replace(ClientPath, "X"))).Output);
        Assert.Empty(HostedPictures.CarriedTexts(new Ping(DateTimeOffset.Now)));
    }

    [Fact]
    public void Chunks_are_staged_and_the_picture_appears_only_after_the_last()
    {
        var put = Guid.NewGuid();
        Assert.Equal(3, HostedPictures.Stage(Server, new TaskPicturePut(put, Relative, Client, 0, TranscriptMirror.Encode([1, 2, 3]), false)).Value);
        Assert.False(File.Exists(ServerPath));
        // A gap is refused.
        Assert.True(HostedPictures.Stage(Server, new TaskPicturePut(put, Relative, Client, 7, TranscriptMirror.Encode([9]), true)).IsFailure);
        Assert.Equal(5, HostedPictures.Stage(Server, new TaskPicturePut(put, Relative, Client, 3, TranscriptMirror.Encode([4, 5]), true)).Value);
        Assert.Equal([1, 2, 3, 4, 5], File.ReadAllBytes(ServerPath));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(ServerPath)!, "*.part"));
    }

    // Task 3c74b7be: a transfer cut off by a dropped link left its staging file for good; the next one clears it, and the
    // start-up sweep clears the rest.
    [Fact]
    public void A_new_transfer_clears_a_cut_off_ones_staging_file_and_the_sweep_the_rest()
    {
        Assert.True(HostedPictures.Stage(Server, new TaskPicturePut(Guid.NewGuid(), Relative, Client, 0, TranscriptMirror.Encode([1]), false)).IsSuccess);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(ServerPath)!, "*.part"));
        Assert.True(HostedPictures.Stage(Server, new TaskPicturePut(Guid.NewGuid(), Relative, Client, 0, TranscriptMirror.Encode([2]), false)).IsSuccess);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(ServerPath)!, "*.part"));
        Assert.Equal(0, HostedPictures.SweepStaging(Server, DateTime.UtcNow.AddHours(-1)));
        Assert.Equal(1, HostedPictures.SweepStaging(Server, DateTime.UtcNow.AddMinutes(1)));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(ServerPath)!, "*.part"));
    }

    [Fact]
    public void A_path_that_is_not_a_picture_of_ours_is_refused()
    {
        Assert.True(HostedPictures.Stage(Server, new TaskPicturePut(Guid.NewGuid(), "task-images/../x.png", Client, 0, "AA", true)).IsFailure);
        Assert.True(HostedPictures.Stage(Server, new TaskPicturePut(Guid.NewGuid(), "settings.json", Client, 0, "AA", true)).IsFailure);
        Assert.False(Directory.Exists(Server));
    }

    [Fact]
    public void The_new_messages_round_trip_on_the_wire()
    {
        var put = new TaskPicturePut(Guid.NewGuid(), Relative, Client, 0, "AQID", true);
        Assert.Equal(put, LinkJson.Read(LinkJson.Write(put)).Value);
        var done = new TaskPicturePutDone(put.Put, 3, null);
        Assert.Equal(done, LinkJson.Read(LinkJson.Write(done)).Value);
        var held = new TaskPictureHeld(put.Put, Relative, Client, 3, "abc");
        Assert.Equal(held, LinkJson.Read(LinkJson.Write(held)).Value);
    }

    // Deskbar task 3c74b7be: the server says it holds a picture only when its copy is the same length and the same bytes.
    [Fact]
    public void The_server_holds_a_picture_only_when_its_copy_is_the_same()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ServerPath)!);
        File.WriteAllBytes(ServerPath, [1, 2, 3]);
        var hash = HostedPictures.Sha256Of(ServerPath).Value;
        Assert.True(HostedPictures.Holds(Server, new TaskPictureHeld(Guid.NewGuid(), Relative, Client, 3, hash)));
        Assert.True(HostedPictures.Holds(Server, new TaskPictureHeld(Guid.NewGuid(), Relative, Client, 3, hash.ToUpperInvariant())));
        Assert.False(HostedPictures.Holds(Server, new TaskPictureHeld(Guid.NewGuid(), Relative, Client, 4, hash)));
        Assert.False(HostedPictures.Holds(Server, new TaskPictureHeld(Guid.NewGuid(), Relative, Client, 3, new string('0', 64))));
        Assert.False(HostedPictures.Holds(Server, new TaskPictureHeld(Guid.NewGuid(), "task-images/../x.png", Client, 3, hash)));
        File.Delete(ServerPath);
        Assert.False(HostedPictures.Holds(Server, new TaskPictureHeld(Guid.NewGuid(), Relative, Client, 3, hash)));
    }

    // Deskbar task 3c74b7be: after a reconnect a server that answers the check is asked, not sent the picture again.
    [Fact]
    public async Task A_reconnect_asks_the_server_and_sends_only_what_it_lacks()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ClientPath)!);
        File.WriteAllBytes(ClientPath, [1, 2, 3]);
        var fake = new FakeServer(Server, check: true);
        using var link = new PictureCarryingLink(fake, Client, _ => { });
        var record = new HostedTask(task, ClientPath);

        // The first time the server lacks it: asked, then sent.
        await link.ToServer(fake.Id, record);
        Assert.Equal(["task-picture-held", "task-picture-put", "hosted-task"], fake.Sent.Select(Kind));
        Assert.Equal([1, 2, 3], File.ReadAllBytes(ServerPath));

        // A reconnect: asked again, and nothing sent.
        fake.Connected = false;
        fake.Changes.OnNext(Unit.Default);
        fake.Connected = true;
        await link.ToServer(fake.Id, record);
        Assert.Equal(["task-picture-held", "task-picture-put", "hosted-task", "task-picture-held", "hosted-task"], fake.Sent.Select(Kind));

        // A server whose copy differs is sent the picture. Another length, so the hash cache (length and write time) cannot
        // take it for the copy it hashed a moment ago within one tick of the file clock.
        File.WriteAllBytes(ServerPath, [9, 9, 9, 9]);
        fake.Connected = false;
        fake.Changes.OnNext(Unit.Default);
        fake.Connected = true;
        await link.ToServer(fake.Id, record);
        Assert.Equal(2, fake.Sent.Count(m => m is TaskPicturePut));
        Assert.Equal([1, 2, 3], File.ReadAllBytes(ServerPath));
    }

    [Fact]
    public async Task The_client_sends_a_messages_pictures_before_it_and_once_per_server()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ClientPath)!);
        var bytes = Enumerable.Range(0, TranscriptMirror.Budget + 10).Select(i => (byte)i).ToArray();
        File.WriteAllBytes(ClientPath, bytes);
        var fake = new FakeServer(Server);
        using var link = new PictureCarryingLink(fake, Client, _ => { });
        var comment = new HostedAct(Guid.NewGuid(), task, "s", HostedActKind.Comment, $"look\n![image](<{ClientPath}>)");

        Assert.True((await link.ToServer(fake.Id, comment)).IsSuccess);
        Assert.Equal(bytes, File.ReadAllBytes(ServerPath));
        // Two chunks, then the comment itself.
        Assert.Equal(["task-picture-put", "task-picture-put", "hosted-act"], fake.Sent.Select(Kind));

        await link.ToServer(fake.Id, comment with { Id = Guid.NewGuid() });
        Assert.Equal(2, fake.Sent.Count(m => m is TaskPicturePut));

        // A server off the link forgets: the next message carries the picture again.
        fake.Connected = false;
        fake.Changes.OnNext(Unit.Default);
        fake.Connected = true;
        await link.ToServer(fake.Id, comment with { Id = Guid.NewGuid() });
        Assert.Equal(4, fake.Sent.Count(m => m is TaskPicturePut));
    }

    [Fact]
    public async Task A_server_without_the_feature_gets_the_message_alone()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ClientPath)!);
        File.WriteAllBytes(ClientPath, [1, 2, 3]);
        var fake = new FakeServer(Server, pictures: false);
        using var link = new PictureCarryingLink(fake, Client, _ => { });
        await link.ToServer(fake.Id, new HostedTask(task, ClientPath));
        Assert.Equal(["hosted-task"], fake.Sent.Select(Kind));
    }

    static string Kind(LinkMessage m) => System.Text.Json.JsonDocument.Parse(LinkJson.Write(m)).RootElement.GetProperty("type").GetString()!;

    // One paired server that stages the pictures it is sent, as RemoteHosting does, and answers each chunk.
    sealed class FakeServer(string folder, bool pictures = true, bool check = false) : IRemoteLink
    {
        public readonly Guid Id = Guid.NewGuid();
        public readonly List<LinkMessage> Sent = [];
        public readonly Subject<Unit> Changes = new();
        readonly Subject<ServerMessage> fromServer = new();
        public bool Connected { get; set; } = true;

        public Task<Result> ToServer(Guid server, LinkMessage message)
        {
            lock (Sent) Sent.Add(message);
            if (message is TaskPicturePut put)
                _ = Task.Run(() =>
                {
                    var staged = HostedPictures.Stage(folder, put);
                    fromServer.OnNext(new ServerMessage(Id, new TaskPicturePutDone(put.Put, staged.GetValueOrDefault(0), staged.IsFailure ? staged.Error : null)));
                });
            if (message is TaskPictureHeld held)
                _ = Task.Run(() => fromServer.OnNext(new ServerMessage(Id, HostedPictures.Holds(folder, held)
                    ? new TaskPicturePutDone(held.Put, held.Length, null)
                    : new TaskPicturePutDone(held.Put, 0, "not held"))));
            return Task.FromResult(Result.Success());
        }

        public IReadOnlyList<ServerLink> Servers =>
        [
            new(Id, "server", new LinkStatus(Connected ? LinkState.Connected : LinkState.Connecting)
            {
                PeerFeatures = !Connected || !pictures ? []
                    : check ? [LinkFeatures.TaskPictures, LinkFeatures.TaskPictureCheck] : [LinkFeatures.TaskPictures],
            }),
        ];

        public IObservable<ServerMessage> FromServer => fromServer;
        public IObservable<Unit> Changed => Changes;
        public LinkStatus Server => new(LinkState.Off);
        public Maybe<string> PairingsProblem => Maybe<string>.None;
        public Maybe<PairAttempt> LastPair => Maybe<PairAttempt>.None;
        public Result<(string Code, string Endpoint, DateTimeOffset Until)> NewPairingCode() => Result.Failure<(string, string, DateTimeOffset)>("no");
        public Result BeginPair(string endpoint, string code) => Result.Failure("no");
        public Result Unpair(string server) => Result.Failure("no");
        public Result Forget() => Result.Failure("no");
        public IObservable<LinkMessage> FromClient => Observable.Never<LinkMessage>();
        public Task<Result> ToClient(LinkMessage message) => Task.FromResult(Result.Failure("no"));
    }
}
