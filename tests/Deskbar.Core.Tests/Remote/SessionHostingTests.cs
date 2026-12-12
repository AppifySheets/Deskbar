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

    // Server-first placement PR 3: the keywords in lower case, busy as auto, a machine name or label as typed.
    [Theory]
    [InlineData("here", "here")]
    [InlineData("Server", "server")]
    [InlineData(" busy ", "auto")]
    [InlineData("AUTO", "auto")]
    [InlineData("IT-PC094", "IT-PC094")]
    [InlineData("gpu_box.2", "gpu_box.2")]
    public void The_words_are_stored_as(string word, string stored) => Assert.Equal(stored, SessionHosting.Parse(word).Value);

    [Theory]
    [InlineData("")]
    [InlineData("two words")]
    [InlineData(@"E:\repos")]
    public void A_word_no_machine_could_have_is_refused(string word) => Assert.True(SessionHosting.Parse(word).IsFailure);

    // A worktree finds its repo's setting, however the path is cased (plan, R9); a repo with none is auto.
    [Fact]
    public void A_worktree_reads_its_repos_setting()
    {
        var hosts = new Dictionary<string, string> { [SessionHosting.KeyOf(@"E:\Repos\DESKBAR\")] = "server" };

        Assert.Equal("server", SessionHosting.Of(hosts, Worktree));
        Assert.Equal("server", SessionHosting.Of(hosts, Repo));
        Assert.Equal(SessionHosting.Auto, SessionHosting.Of(hosts, @"E:\repos\Other"));
        Assert.Equal(SessionHosting.Auto, SessionHosting.Of(null, Repo));
        // A word that is no keyword comes back as stored; SessionPlacement.WantedFor decides what it means.
        Assert.Equal("moon", SessionHosting.Of(new Dictionary<string, string> { [SessionHosting.KeyOf(Repo)] = "moon" }, Repo));
    }

    // Report Deskbar-reports#78, fault 2 (measured again in report b2a5c5e3): `remote run-on E:/repos/freight server` stored
    // a key with forward slashes, and a session's folder, with backslashes, never found it. Either way of typing is the same
    // key now, and a key stored the old way is still found.
    [Fact]
    public void Slashes_either_way_are_the_same_setting()
    {
        Assert.Equal(SessionHosting.KeyOf(@"E:\repos\freight"), SessionHosting.KeyOf("E:/repos/freight/"));
        Assert.Equal(SessionHosting.KeyOf(@"E:\repos\freight"), SessionHosting.KeyOf("e:/Repos/Freight/.claude/worktrees/topic"));
        var typedWithSlashes = new Dictionary<string, string> { [SessionHosting.KeyOf("E:/repos/freight")] = "server" };
        Assert.Equal("server", SessionHosting.Of(typedWithSlashes, @"E:\repos\freight"));
        var typedWithBackslashes = new Dictionary<string, string> { [SessionHosting.KeyOf(@"E:\repos\freight")] = "server" };
        Assert.Equal("server", SessionHosting.Of(typedWithBackslashes, "E:/repos/freight/.claude/worktrees/topic"));
        var storedBeforeTheFix = new Dictionary<string, string> { ["e:/repos/freight"] = "server" };
        Assert.Equal("server", SessionHosting.Of(storedBeforeTheFix, @"E:\repos\freight\.claude\worktrees\topic"));
    }

    // Report Deskbar-reports#78, fault 3: the trace's words name the key looked up, so a miss shows.
    [Fact]
    public void The_setting_in_words_names_the_key()
    {
        var hosts = new Dictionary<string, string> { [@"e:\repos\freight"] = "server", [@"e:\repos\other"] = "here" };

        Assert.Contains(@"no run-on setting names e:\repos\deskbar, so it is auto", SessionHosting.Describe(hosts, Repo));
        Assert.Contains(@"e:\repos\freight", SessionHosting.Describe(hosts, Repo));
        Assert.Contains("set to here", SessionHosting.Describe(hosts, @"E:\repos\other"));
    }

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
