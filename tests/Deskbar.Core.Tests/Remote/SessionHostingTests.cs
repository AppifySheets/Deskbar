using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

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
    // ---- origin/HEAD naming a branch that is gone (Deskbar task 527bea21, SessionHosting.WithDefaultBranch) ----

    // Git for WithDefaultBranch: origin/HEAD names `originHead`, and only the branches in `present` exist as origin/<name>.
    // `lsRemote` is what origin itself answers. Every call is recorded.
    sealed class HeadGit(string originHead, string[] present, string? lsRemote = null) : IGit
    {
        public List<string> Calls { get; } = [];

        public Task<Result<string>> Run(string repoOrWorktree, params string[] arguments)
        {
            Calls.Add(string.Join(' ', arguments));
            return Task.FromResult(arguments switch
            {
                // As git does: the target is printed even when that ref does not exist (measured, exit 0).
                ["symbolic-ref", "refs/remotes/origin/HEAD"] => Result.Success($"refs/remotes/origin/{originHead}\n"),
                ["rev-parse", "--verify", "--quiet", var name] => present.Any(b => name == $"refs/remotes/origin/{b}")
                    ? Result.Success("abc\n") : Result.Failure<string>("not a ref"),
                ["ls-remote", "--symref", "origin", "HEAD"] => lsRemote is null ? Result.Failure<string>("offline") : Result.Success(lsRemote),
                ["remote", "set-head", "origin", _] => Result.Success(""),
                _ => Result.Failure<string>($"unexpected git {string.Join(' ', arguments)}"),
            });
        }

        public Task<Result<string>> Run(string repoOrWorktree, TimeSpan timeout, params string[] arguments) => Run(repoOrWorktree, arguments);
    }

    static SessionHosting.FolderFacts CleanMainCheckout() => Facts(upstream: "origin/main") with { MainCheckout = true };

    [Fact]
    public async Task An_origin_HEAD_that_still_exists_is_the_default_branch() =>
        Assert.Equal(Maybe.From("develop"), (await SessionHosting.WithDefaultBranch(new HeadGit("develop", ["develop", "main"]), Repo, CleanMainCheckout())).DefaultBranch);

    // The repo renamed master to main on GitHub: the clone's origin/HEAD still says master, whose ref fetch --prune removed.
    [Fact]
    public async Task An_origin_HEAD_naming_a_branch_that_is_gone_falls_through_to_origin_main() =>
        Assert.Equal(Maybe.From("main"), (await SessionHosting.WithDefaultBranch(new HeadGit("master", ["main"]), Repo, CleanMainCheckout())).DefaultBranch);

    [Fact]
    public async Task An_origin_HEAD_naming_a_branch_that_is_gone_asks_origin_and_stores_its_answer()
    {
        var git = new HeadGit("master", ["develop"], lsRemote: "ref: refs/heads/develop\tHEAD\n");
        Assert.Equal(Maybe.From("develop"), (await SessionHosting.WithDefaultBranch(git, Repo, CleanMainCheckout())).DefaultBranch);
        Assert.Contains("remote set-head origin develop", git.Calls);
    }

    // ---- a task branch never pushed (Deskbar-reports #88, SessionHosting.Published) ----

    // Git for Published: a linked worktree on `branch`, with origin's default branch main and `lacking` commits origin lacks;
    // `remoteBranch` says origin/<branch> exists. Once pushed, the upstream reads origin/<branch>. Every call is recorded.
    sealed class PublishGit(string branch, int lacking = 0, bool remoteBranch = false, bool pushFails = false, bool hadUpstream = false,
        string originHead = "main", bool detached = false) : IGit
    {
        public List<string> Calls { get; } = [];
        bool pushed;

        public Task<Result<string>> Run(string repoOrWorktree, params string[] arguments)
        {
            Calls.Add(string.Join(' ', arguments));
            return Task.FromResult(arguments switch
            {
                ["symbolic-ref", "--quiet", "HEAD"] => detached ? Result.Failure<string>("not a symbolic ref") : Result.Success($"refs/heads/{branch}\n"),
                ["symbolic-ref", "refs/remotes/origin/HEAD"] => Result.Success($"refs/remotes/origin/{originHead}\n"),
                ["config", "--get", _] => hadUpstream ? Result.Success($"refs/heads/{branch}\n") : Result.Failure<string>("not set"),
                ["rev-parse", "--verify", "--quiet", var name] => name == $"refs/remotes/origin/{branch}" && remoteBranch ? Result.Success("abc\n") : Result.Failure<string>("not a ref"),
                ["rev-list", "--count", "HEAD", "--not", "--remotes=origin"] => Result.Success($"{lacking}\n"),
                ["push", ..] when pushFails => Result.Failure<string>("fatal: could not read from remote"),
                ["push", ..] => Ok(() => pushed = true),
                ["remote", "get-url", "origin"] => Result.Success(Origin + "\n"),
                ["rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}"] => pushed ? Result.Success($"origin/{branch}\n") : Result.Failure<string>("no upstream"),
                ["rev-list", "--count", "@{u}..HEAD"] => Result.Success("0\n"),
                ["status", "--porcelain", "--untracked-files=no"] => Result.Success(""),
                ["rev-parse", "--path-format=absolute", "--git-dir", "--git-common-dir"] => Result.Success("E:/repos/Deskbar/.git/worktrees/topic\nE:/repos/Deskbar/.git\n"),
                _ => Result.Failure<string>($"unexpected git {string.Join(' ', arguments)}"),
            });
        }

        static Result<string> Ok(Action act)
        {
            act();
            return Result.Success("");
        }

        public Task<Result<string>> Run(string repoOrWorktree, TimeSpan timeout, params string[] arguments) => Run(repoOrWorktree, arguments);
    }

    static SessionHosting.FolderFacts NoUpstream(bool dirty = false) => Facts(upstream: null, dirty: dirty);

    [Fact]
    public async Task A_clean_worktree_branch_with_nothing_of_its_own_is_pushed_and_then_taken()
    {
        var git = new PublishGit("topic");

        var facts = await SessionHosting.Published(git, Worktree, NoUpstream());

        Assert.Contains("push --set-upstream origin refs/heads/topic:refs/heads/topic", git.Calls);
        Assert.DoesNotContain(git.Calls, c => c.StartsWith("ls-remote", StringComparison.Ordinal));
        Assert.Equal("origin/topic", facts.Value.Upstream.Value);
        Assert.Equal("topic", SessionHosting.Folder(Worktree, Repos, facts.Value).Value.Branch);
    }

    // The usual worktree here tracks origin/main (`git worktree add -b topic ... origin/main`): its upstream is not its own,
    // so it would go to the server as "main"; its branch is pushed instead (second review of the fix).
    [Fact]
    public async Task A_worktree_branch_tracking_origin_main_is_pushed_under_its_own_name()
    {
        var git = new PublishGit("topic");

        var facts = await SessionHosting.Published(git, Worktree, Facts(upstream: "origin/main"));

        Assert.Contains("push --set-upstream origin refs/heads/topic:refs/heads/topic", git.Calls);
        Assert.Equal("topic", SessionHosting.Folder(Worktree, Repos, facts.Value).Value.Branch);
    }

    [Theory]
    [InlineData("topic", 2, false, false, "main", false)]   // commits origin lacks: the person's to push
    [InlineData("topic", 0, true, false, "main", false)]    // origin has a branch of that name already
    [InlineData("main", 0, false, false, "main", false)]    // main and master are never pushed to
    [InlineData("master", 0, false, false, "main", false)]
    [InlineData("trunk", 0, false, false, "trunk", false)]  // nor origin's default branch by another name
    [InlineData("topic", 0, false, true, "main", false)]    // a branch whose upstream was merged and deleted
    [InlineData("topic", 0, false, false, "main", true)]    // detached: no branch to push
    public async Task Anything_else_is_left_to_Folder_as_it_was(string branch, int lacking, bool remoteBranch, bool hadUpstream, string originHead, bool detached)
    {
        var git = new PublishGit(branch, lacking, remoteBranch, hadUpstream: hadUpstream, originHead: originHead, detached: detached);

        var facts = await SessionHosting.Published(git, Worktree, NoUpstream());

        Assert.DoesNotContain(git.Calls, c => c.StartsWith("push", StringComparison.Ordinal));
        Assert.True(facts.Value.Upstream.HasNoValue);
    }

    [Fact]
    public async Task A_dirty_worktree_a_main_checkout_a_branch_with_an_upstream_and_a_non_GitHub_origin_ask_git_nothing()
    {
        foreach (var facts in new[] { NoUpstream(dirty: true), NoUpstream() with { MainCheckout = true }, Facts(origin: "https://gitlab.com/a/b.git", upstream: null) })
        {
            var git = new PublishGit("topic");

            Assert.Equal(facts, (await SessionHosting.Published(git, Worktree, facts)).Value);
            Assert.Empty(git.Calls);
        }
        // A branch with its own upstream (origin/topic) reads only which branch it is on.
        var own = new PublishGit("topic");
        Assert.Equal(Facts(), (await SessionHosting.Published(own, Worktree, Facts())).Value);
        Assert.DoesNotContain(own.Calls, c => c.StartsWith("push", StringComparison.Ordinal));
    }

    // A person's own `git worktree add` folder, outside .claude\worktrees, never gets a branch on origin (review of the fix).
    [Fact]
    public async Task A_worktree_that_is_not_Claudes_is_never_pushed()
    {
        var git = new PublishGit("topic");

        var facts = await SessionHosting.Published(git, @"E:\repos\Deskbar-experiment", NoUpstream());

        Assert.True(facts.Value.Upstream.HasNoValue);
        Assert.Empty(git.Calls);
    }

    [Fact]
    public async Task A_push_that_fails_is_the_refusal_with_gits_reason()
    {
        var refused = await SessionHosting.Published(new PublishGit("topic", pushFails: true), Worktree, NoUpstream());

        Assert.Contains("could not read from remote", refused.Error);
    }
}
