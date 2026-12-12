using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// Where a task's session runs and what its folder tells the server (remote sessions step 3, plan PR C; SessionHosting).
public class SessionHostingTests
{
    const string Repos = @"E:\repos";
    const string Repo = @"E:\repos\Deskbar";
    const string Worktree = @"E:\repos\Deskbar\.claude\worktrees\topic";
    const string Origin = "https://github.com/AppifySheets/Deskbar.git";

    static SessionHosting.FolderFacts Facts(string? origin = Origin, string? upstream = "origin/topic", bool dirty = false, int ahead = 0) =>
        new(Maybe.From(origin!), Maybe.From(upstream!), dirty, ahead);

    // ---- the setting ----

    [Theory]
    [InlineData("here", SessionHost.ThisPc)]
    [InlineData("Server", SessionHost.Server)]
    [InlineData(" busy ", SessionHost.ServerWhenBusy)]
    public void The_words_read_and_write_back(string word, SessionHost host)
    {
        Assert.Equal(host, SessionHosting.Parse(word).Value);
        Assert.Equal(host, SessionHosting.Parse(SessionHosting.Word(host)).Value);
    }

    [Fact]
    public void An_unknown_word_is_refused() => Assert.True(SessionHosting.Parse("cloud").IsFailure);

    // A worktree finds its repo's setting, however the path is cased (plan, R9).
    [Fact]
    public void A_worktree_reads_its_repos_setting()
    {
        var hosts = new Dictionary<string, string> { [SessionHosting.KeyOf(@"E:\Repos\DESKBAR\")] = "server" };

        Assert.Equal(SessionHost.Server, SessionHosting.Of(hosts, Worktree));
        Assert.Equal(SessionHost.Server, SessionHosting.Of(hosts, Repo));
        Assert.Equal(SessionHost.ThisPc, SessionHosting.Of(hosts, @"E:\repos\Other"));
        Assert.Equal(SessionHost.ThisPc, SessionHosting.Of(null, Repo));
        // A word this build does not know reads as this PC, never as an error.
        Assert.Equal(SessionHost.ThisPc, SessionHosting.Of(new Dictionary<string, string> { [SessionHosting.KeyOf(Repo)] = "moon" }, Repo));
    }

    // Report Deskbar-reports#78, fault 2: `remote run-on E:/repos/freight server` stored a key with forward slashes, and a
    // session's folder, with backslashes, never found it. Either way of typing is the same key now, and a key stored the
    // old way is still found.
    [Fact]
    public void Slashes_either_way_are_the_same_setting()
    {
        Assert.Equal(SessionHosting.KeyOf(@"E:\repos\freight"), SessionHosting.KeyOf("E:/repos/freight/"));
        var typedWithSlashes = new Dictionary<string, string> { [SessionHosting.KeyOf("E:/repos/freight")] = "server" };
        Assert.Equal(SessionHost.Server, SessionHosting.Of(typedWithSlashes, @"E:\repos\freight"));
        var storedBeforeTheFix = new Dictionary<string, string> { ["e:/repos/freight"] = "server" };
        Assert.Equal(SessionHost.Server, SessionHosting.Of(storedBeforeTheFix, @"E:\repos\freight\.claude\worktrees\topic"));
    }

    // Report Deskbar-reports#78, fault 3: why a start stays here names the key looked up, so a miss shows in the trace.
    [Fact]
    public void Why_a_start_stays_here_names_the_key()
    {
        var hosts = new Dictionary<string, string> { [@"e:\repos\freight"] = "busy", [@"e:\repos\other"] = "here" };

        Assert.Contains(@"no run-on setting names e:\repos\deskbar", SessionHosting.WhyHere(hosts, Repo, busy: false));
        Assert.Contains(@"e:\repos\freight", SessionHosting.WhyHere(hosts, Repo, busy: false));
        Assert.Contains("only while this PC is busy", SessionHosting.WhyHere(hosts, @"E:\repos\freight", busy: false));
        Assert.Contains("set to here", SessionHosting.WhyHere(hosts, @"E:\repos\other", busy: true));
    }

    [Theory]
    [InlineData(SessionHost.ThisPc, false, false)]
    [InlineData(SessionHost.ThisPc, true, false)]
    [InlineData(SessionHost.Server, false, true)]
    [InlineData(SessionHost.Server, true, true)]
    [InlineData(SessionHost.ServerWhenBusy, false, false)]
    [InlineData(SessionHost.ServerWhenBusy, true, true)]
    public void The_host_decision(SessionHost host, bool busy, bool toServer) =>
        Assert.Equal(toServer, SessionHosting.ToServer(host, busy));

    // ---- the folder ----

    [WindowsFact]
    public void A_pushed_worktree_sends_its_repo_path_and_branch()
    {
        var folder = SessionHosting.Folder(Worktree, Repos, Facts(upstream: "origin/feature/x")).Value;

        Assert.Equal(new HostedFolder("Deskbar", Origin, "feature/x"), folder);
    }

    // Review of PR C, finding 4: the main checkout must be pushed too, and sends its branch like a worktree.
    [WindowsFact]
    public void The_main_checkout_sends_its_branch_and_needs_an_upstream()
    {
        Assert.Equal(new HostedFolder("Deskbar", Origin, "main"), SessionHosting.Folder(Repo, Repos, Facts(upstream: "origin/main")).Value);
        Assert.True(SessionHosting.Folder(Repo, Repos, Facts(upstream: null)).IsFailure);
    }

    [Fact]
    public void A_repo_outside_the_repos_folder_sends_no_relative_path()
    {
        Assert.Null(SessionHosting.Folder(@"D:\elsewhere\Deskbar", Repos, Facts()).Value.Relative);
        Assert.Null(SessionHosting.Folder(Repo, null, Facts()).Value.Relative);
    }

    [Fact]
    public void What_the_server_would_not_have_keeps_the_start_here()
    {
        Assert.True(SessionHosting.Folder(Worktree, Repos, Facts(origin: null)).IsFailure);
        Assert.True(SessionHosting.Folder(Worktree, Repos, Facts(origin: "https://gitlab.com/o/r.git")).IsFailure);
        Assert.True(SessionHosting.Folder(Worktree, Repos, Facts(dirty: true)).IsFailure);
        Assert.True(SessionHosting.Folder(Worktree, Repos, Facts(upstream: null)).IsFailure);
        Assert.True(SessionHosting.Folder(Worktree, Repos, Facts(ahead: 2)).IsFailure);
        Assert.True(SessionHosting.Folder(Worktree, Repos, Facts(upstream: "fork/topic")).IsFailure);
        Assert.Contains("1 commit not pushed", SessionHosting.Folder(Repo, Repos, Facts(ahead: 1)).Error);
    }
}
