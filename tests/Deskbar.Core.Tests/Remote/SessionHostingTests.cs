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

    // ---- a fresh start (task 12bb31f2) ----

    // The facts of a main checkout whose origin's default branch git could tell (or not).
    static SessionHosting.FolderFacts MainCheckout(string? upstream = null, bool dirty = true, int ahead = 0, string? defaultBranch = "main") =>
        Facts(upstream: upstream, dirty: dirty, ahead: ahead) with { MainCheckout = true, DefaultBranch = Maybe.From(defaultBranch!) };

    // Measured on v2.6.219: a main checkout detached, on a local branch with no upstream, or with changes kept every fresh
    // start on this PC. Its branch and changes are not the task's work, so it goes on origin's default branch, fresh.
    [WindowsFact]
    public void A_main_checkout_starts_fresh_on_the_default_branch_whatever_its_own_state()
    {
        var expected = new HostedFolder("Deskbar", Origin, "main") { Fresh = true };

        Assert.Equal(expected, SessionHosting.StartFolder(Repo, Repos, MainCheckout()).Value);
        Assert.Equal(expected, SessionHosting.StartFolder(Repo, Repos, MainCheckout(upstream: "origin/bump-x", ahead: 3)).Value);
        Assert.Equal(expected, SessionHosting.StartFolder(Repo, Repos, MainCheckout(upstream: "fork/topic", dirty: false)).Value);
    }

    // Review of PR 1209, finding 5: a main checkout Folder takes (clean, pushed, on an origin branch) starts on that branch,
    // as before, when that branch is not origin's default one; so does one whose default branch git could not say.
    [WindowsFact]
    public void A_clean_pushed_main_checkout_keeps_its_branch()
    {
        var clean = MainCheckout(upstream: "origin/feature/x", dirty: false);

        Assert.Equal(new HostedFolder("Deskbar", Origin, "feature/x"), SessionHosting.StartFolder(Repo, Repos, clean).Value);
        Assert.Equal(new HostedFolder("Deskbar", Origin, "main"),
            SessionHosting.StartFolder(Repo, Repos, MainCheckout(upstream: "origin/main", dirty: false, defaultBranch: null)).Value);
    }

    // Task fbaadca1, measured 2026-12-13 on 2.6.229: a clean main checkout on main was sent plainly, so the server put the
    // session in its one shared remote-main worktree, and a second task of the repo was refused there ("in use by another
    // hosted session") and waited for good. On the default branch it goes fresh, into a worktree of the task's own.
    [WindowsFact]
    public void A_clean_main_checkout_on_the_default_branch_goes_fresh()
    {
        var expected = new HostedFolder("Deskbar", Origin, "main") { Fresh = true };

        Assert.Equal(expected, SessionHosting.StartFolder(Repo, Repos, MainCheckout(upstream: "origin/main", dirty: false)).Value);
        Assert.Equal(new HostedFolder("Deskbar", Origin, "master") { Fresh = true },
            SessionHosting.StartFolder(Repo, Repos, MainCheckout(upstream: "origin/master", dirty: false, defaultBranch: "master")).Value);
        // A linked worktree on main is a task's own work, sent as its branch whatever origin's default is.
        Assert.Equal(new HostedFolder("Deskbar", Origin, "main"),
            SessionHosting.StartFolder(Worktree, Repos, Facts(upstream: "origin/main") with { DefaultBranch = "main" }).Value);
    }

    // A restart of a session that began fresh (SessionMover) builds its folder the same way.
    [WindowsFact]
    public void A_fresh_folder_is_the_default_branch_marked_fresh() =>
        Assert.Equal(new HostedFolder("Deskbar", Origin, "main") { Fresh = true },
            SessionHosting.FreshFolder(Repo, Repos, MainCheckout(upstream: "origin/main", dirty: false)).Value);

    [Fact]
    public void A_main_checkout_still_needs_a_github_origin_and_a_default_branch()
    {
        Assert.True(SessionHosting.StartFolder(Repo, Repos, MainCheckout() with { Origin = Maybe<string>.None }).IsFailure);
        Assert.True(SessionHosting.StartFolder(Repo, Repos, MainCheckout() with { Origin = "https://gitlab.com/o/r.git" }).IsFailure);
        Assert.Contains("default branch", SessionHosting.StartFolder(Repo, Repos, MainCheckout(defaultBranch: null)).Error);
    }

    // A linked worktree is a task's own work: a fresh start from one keeps every check, and is not marked fresh.
    [WindowsFact]
    public void A_linked_worktree_start_keeps_the_pushed_and_clean_checks()
    {
        Assert.Equal(new HostedFolder("Deskbar", Origin, "feature/x"), SessionHosting.StartFolder(Worktree, Repos, Facts(upstream: "origin/feature/x")).Value);
        Assert.True(SessionHosting.StartFolder(Worktree, Repos, Facts(dirty: true)).IsFailure);
        Assert.True(SessionHosting.StartFolder(Worktree, Repos, Facts(upstream: null)).IsFailure);
        Assert.True(SessionHosting.StartFolder(Worktree, Repos, Facts(ahead: 1)).IsFailure);
    }

    // "Restart on" goes through Folder, which a main checkout's facts do not change.
    [Fact]
    public void Folder_ignores_the_main_checkout_facts()
    {
        Assert.True(SessionHosting.Folder(Repo, Repos, MainCheckout()).IsFailure);
        Assert.False(SessionHosting.Folder(Repo, Repos, MainCheckout(upstream: "origin/main", dirty: false)).Value.Fresh);
    }

    [Theory]
    [InlineData("E:/repos/Deskbar/.git\nE:/repos/Deskbar/.git\n", true)]
    [InlineData("e:/repos/Deskbar/.git\nE:\\repos\\Deskbar\\.git/\n", true)]
    [InlineData("E:/repos/Deskbar/.git/worktrees/topic\nE:/repos/Deskbar/.git\n", false)]
    [InlineData("", false)]
    public void A_main_checkout_is_told_by_its_git_dirs(string output, bool main) =>
        Assert.Equal(main, SessionHosting.IsMainCheckout(output));

    [Theory]
    [InlineData("refs/remotes/origin/main\n", "main")]
    [InlineData("refs/remotes/origin/release/2.x", "release/2.x")]
    [InlineData("refs/remotes/origin/", null)]
    [InlineData("refs/heads/main", null)]
    public void The_default_branch_from_symbolic_ref(string output, string? branch) =>
        Assert.Equal(Maybe.From(branch!), SessionHosting.DefaultBranchFromSymbolicRef(output));

    [Theory]
    [InlineData("ref: refs/heads/main\tHEAD\n4b825dc642cb6eb9a060e54bf8d69288fbee4904\tHEAD\n", "main")]
    [InlineData("ref: refs/heads/develop\tHEAD", "develop")]
    [InlineData("4b825dc642cb6eb9a060e54bf8d69288fbee4904\tHEAD\n", null)]
    [InlineData("", null)]
    public void The_default_branch_from_ls_remote(string output, string? branch) =>
        Assert.Equal(Maybe.From(branch!), SessionHosting.DefaultBranchFromLsRemote(output));
}
