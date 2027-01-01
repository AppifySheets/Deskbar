using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Tasks;
using Microsoft.Reactive.Testing;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// DEPLOY RECIPES (Deskbar task 30a1e404, spec docs/superpowers/specs/2026-11-29-deploy-recipes-design.md). A session
// hands Deskbar the page its app reports its commit on (`task deploy-check -`, the URL on stdin), and Deskbar checks the deploy itself
// every 5 minutes, with no session woken: DeployPages reads the page, DeployRecipes holds the rules, DeployRecipeWatch
// the timer, TaskService the board's half. Pages and GitHub are fakes here: dictionaries the tests fill.
public sealed class DeployRecipesTests : IDisposable
{
    static readonly DateTimeOffset Now = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
    static readonly PullRequestLink Portal = new("AppifySheets", "iam.ge", 618);
    static readonly PullRequestLink Stacks = new("AppifySheets", "stacks", 12);
    static readonly PullRequestLink Ours = new("AppifySheets", "Deskbar", 700);
    static readonly RunningBuild Build = new("AppifySheets", "Deskbar", "2.6.104", "0123456789abcdef0123456789abcdef01234567");
    const string Page = "https://app.iam.ge/version";
    const string Page2 = "https://admin.iam.ge/version";
    const string Body = "2026.11.29.14-f1dab20";

    static readonly PullRequestArrival Holds = new(PullRequestState.Merged, true);
    static readonly PullRequestArrival NotYetThere = new(PullRequestState.Merged, false);
    static readonly PullRequestArrival StillOpen = new(PullRequestState.Open, false);
    static readonly PullRequestArrival ClosedUnmerged = new(PullRequestState.Closed, false);

    readonly string dir = Path.Combine(Path.GetTempPath(), "deskbar-recipes-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    static TaskSession Live(string id = "s1") => new(id, @"C:\repos\iam.ge", Now.AddHours(-2), Maybe<DateTimeOffset>.None);

    // A Claude task with the given pull requests recorded, In progress.
    static TaskItem Work(params PullRequestLink[] links) =>
        new TaskItem(Guid.NewGuid(), "Portal: last seen", Maybe<Guid>.None, TaskStatus.InProgress, "", Maybe<string>.None,
            Now.AddHours(-2), Now.AddHours(-1), Now.AddHours(-2), [Live()], []) { PullRequests = links };

    static DeployRecipe Recipe(DeployRecipeState? state = null, DateTimeOffset? setAt = null) =>
        new([Page], "appifysheets/iam.ge", setAt ?? Now, state ?? new DeployRecipeState.Live());

    // --- reading a page ------------------------------------------------------------------------------------------------

    [Fact]
    public void CommitIn_takes_the_last_hex_run_with_a_letter()
    {
        Assert.Equal("f1dab20", DeployPages.CommitIn(Body).Value);
        Assert.Equal("0a1b2c3d4e", DeployPages.CommitIn("2.6.23+0a1b2c3d4e").Value);
        Assert.Equal("abcdef0123456789", DeployPages.CommitIn("""{"version":"1.2.3","commit":"ABCDEF0123456789","built":"20261129"}""").Value);
        // A date is all digits: a run with a letter wins even when it comes first.
        Assert.Equal("f1dab20", DeployPages.CommitIn("f1dab20 built 20261129").Value);
        // With no run holding a letter, the last run of 7 to 40 hex digits.
        Assert.Equal("20261130", DeployPages.CommitIn("20261129 then 20261130").Value);
        // Too short, too long, or not hex: none.
        Assert.True(DeployPages.CommitIn("v1.2.3 abc123 ok").HasNoValue);
        Assert.True(DeployPages.CommitIn(new string('a', 41)).HasNoValue);
        Assert.True(DeployPages.CommitIn("").HasNoValue);
        Assert.True(DeployPages.CommitIn("deployment ready").HasNoValue);
    }

    // A value the page labels as the commit wins over the guess (review finding): a build id after it, or a hex-looking
    // version, would otherwise be taken.
    [Fact]
    public void CommitIn_prefers_a_value_labelled_as_the_commit()
    {
        Assert.Equal("0a1b2c3", DeployPages.CommitIn("""{"commit":"0a1b2c3","build":"deadbeef1"}""").Value);
        Assert.Equal("0a1b2c3d", DeployPages.CommitIn("""{"gitCommit": "0A1B2C3D", "image": "cafe12345"}""").Value);
        Assert.Equal("1234567", DeployPages.CommitIn("version=2.6.1\nrev=1234567\nbuild=abcdef9").Value);
        Assert.Equal("abc1234", DeployPages.CommitIn("SHA: abc1234 built from beef5678").Value);
        Assert.Equal("feed123", DeployPages.CommitIn("revision: feed123").Value);
        // Not a label: "commitDate", "prev" and "sha256" are other keys, so the guess decides.
        Assert.Equal("c0ffee1", DeployPages.CommitIn("""{"commitDate":"20261129","id":"c0ffee1"}""").Value);
        Assert.Equal("c0ffee1", DeployPages.CommitIn("prev: 1234567, now c0ffee1").Value);
    }

    [Fact]
    public void ShownAround_names_the_text_around_the_commit()
    {
        Assert.Equal(Body, DeployPages.ShownAround($"<p>Version {Body}</p>", "f1dab20"));
        Assert.Equal("abcdef0123456789", DeployPages.ShownAround("""{"commit":"abcdef0123456789"}""", "abcdef0123456789"));
        Assert.Equal("f1dab20", DeployPages.ShownAround("nothing here", "f1dab20"));
    }

    // A fake server: the status and body it answers, and the requests it saw.
    sealed class Answering(System.Net.HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen.Add(request);
            return System.Threading.Tasks.Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    [Fact]
    public async Task ReadAsync_reads_at_most_4_KB_and_names_a_bad_answer()
    {
        var big = new Answering(System.Net.HttpStatusCode.OK, Body + new string(' ', 10_000) + "deadbeef1");
        var text = await DeployPages.ReadAsync(new HttpClient(big), Page);
        Assert.Equal(DeployPages.MaxBytes, text.Value.Length);
        Assert.Equal("f1dab20", DeployPages.CommitIn(text.Value).Value);

        var missing = await DeployPages.ReadAsync(new HttpClient(new Answering(System.Net.HttpStatusCode.NotFound, "")), Page);
        Assert.Equal("answered 404 Not Found", missing.Error);

        // The client the app and the CLI read with carries Deskbar's User-Agent.
        using var client = DeployPages.NewClient("2.6.104+0a1b2c3d4e");
        Assert.Equal("Deskbar/2.6.104+0a1b2c3d4e", client.DefaultRequestHeaders.UserAgent.ToString());
        Assert.Equal(DeployPages.Timeout, client.Timeout);
    }

    // The client reads each page before a recipe is handed over and refuses, with the reason per URL, when one cannot be
    // used; nothing is sent then. Any other command passes through without a page being read.
    [Fact]
    public async Task Precheck_refuses_pages_that_answer_badly_or_hold_no_commit()
    {
        var pages = new Dictionary<string, Result<string>>
        {
            [Page] = Result.Failure<string>("answered 404 Not Found"),
            [Page2] = "ok",
            ["https://good.example/v"] = Body,
        };
        var read = new List<string>();
        Task<Result<string>> Read(string url)
        {
            read.Add(url);
            return System.Threading.Tasks.Task.FromResult(pages[url]);
        }

        var sent = 0;
        Task<ControlReply> Send()
        {
            sent++;
            return System.Threading.Tasks.Task.FromResult(new ControlReply(ControlReply.Ok, """{"id":"abcd1234","title":"Portal"}"""));
        }

        var refused = await DeployPages.Checked(["task", "deploy-check", Page, Page2, "--session", "s1", "--from", @"C:\x"], Read, Send);
        Assert.Equal(ControlReply.Failed, refused.ExitCode);
        Assert.Contains($"- {Page}: answered 404 Not Found", refused.Output);
        Assert.Contains($"- {Page2}: holds no commit", refused.Output);
        Assert.Equal(0, sent);

        // Every page read: the command is sent, and the reply says what was read from each page.
        var reply = await DeployPages.Checked(["task", "deploy-check", "abcd1234", "https://good.example/v"], Read, Send);
        Assert.Equal(1, sent);
        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Contains("\"title\": \"Portal\"", reply.Output);
        Assert.Matches("\"deployCheckRead\":\\s*\\[\\s*\\{\\s*\"url\":\\s*\"https://good.example/v\",\\s*\"commit\":\\s*\"f1dab20\",\\s*\"shown\":\\s*\"2026.11.29.14-f1dab20\"", reply.Output);

        // Another command is just sent, and no page is read.
        read.Clear();
        Assert.Equal(ControlReply.Ok, (await DeployPages.Checked(["task", "list"], Read, Send)).ExitCode);
        Assert.Empty(read);
        Assert.Equal(2, sent);
        // A refusal from Deskbar comes back as it is.
        var failed = DeployPages.WithReads(ControlReply.Fail("no"), [new PageCommit(Page, "f1dab20", Body)]);
        Assert.Equal("no", failed.Output);
    }

    // A server that sends its headers and then never the body (review finding): the read stops at its deadline instead of
    // hanging the watch, and one that breaks off mid-body is a failure, never an exception.
    sealed class Stalling(Func<CancellationToken, Task<int>> body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            System.Threading.Tasks.Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StreamContent(new Stalled(body)) });
    }

    sealed class Stalled(Func<CancellationToken, Task<int>> read) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => read(CancellationToken.None).GetAwaiter().GetResult();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => new(read(cancellationToken));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_body_that_stalls_or_breaks_is_a_failure_within_the_deadline()
    {
        var stalled = new HttpClient(new Stalling(async cancel =>
        {
            await System.Threading.Tasks.Task.Delay(System.Threading.Timeout.Infinite, cancel);
            return 0;
        }));
        var started = DateTime.UtcNow;
        var slow = await DeployPages.ReadAsync(stalled, Page, timeout: TimeSpan.FromMilliseconds(200));
        Assert.Equal("no answer within 0.2 seconds", slow.Error);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));

        var broken = await DeployPages.ReadAsync(new HttpClient(new Stalling(_ => throw new IOException("connection reset"))), Page);
        Assert.Equal("could not be read: connection reset", broken.Error);
    }

    [Fact]
    public void The_client_finds_the_pages_among_the_words()
    {
        Assert.Equal([Page], ControlArguments.DeployCheckUrls(["task", "deploy-check", Page, "--repo", "o/r", "--session", "s1", "--from", @"C:\x"]).Value);
        // The by-id form: the id is no page.
        Assert.Equal([Page, Page2], ControlArguments.DeployCheckUrls(["task", "deploy-check", "abcd1234", Page, Page2]).Value);
        // A value of an option is never a page, even when it looks like one.
        Assert.Equal([Page2], ControlArguments.DeployCheckUrls(["task", "deploy-check", "--repo", Page, Page2]).Value);
        Assert.True(ControlArguments.DeployCheckUrls(["task", "deployed", Page, "--session", "s1"]).HasNoValue);
        // The `-` form (review finding: a URL with & broke on cmd's command line): stdin takes the dash's place as one
        // word, which may hold several pages, line or space separated; --repo stays on the command line.
        var piped = ControlArguments.WithInput(["task", "deploy-check", "-", "--repo", "o/r", "--session", "s1"], () => $"{Page}?a=1&b=2\r\n{Page2}\n");
        Assert.Equal(["task", "deploy-check", $"{Page}?a=1&b=2\r\n{Page2}", "--repo", "o/r", "--session", "s1"], piped);
        Assert.Equal([$"{Page}?a=1&b=2", Page2], ControlArguments.DeployCheckUrls(piped).Value);
        Assert.Equal([$"{Page}?a=1&b=2", Page2], DeployRecipes.Words([$"{Page}?a=1&b=2\r\n{Page2}", "--repo", "o/r"]).Value.Urls);
        var byId = ControlArguments.WithInput(["task", "deploy-check", "abcd1234", "-"], () => Page);
        Assert.Equal(["task", "deploy-check", "abcd1234", Page], byId);
        // The trace shows the pages as a length, like every other text form, and keeps the id.
        Assert.Equal($"task deploy-check abcd1234 ({Page.Length} characters)", ControlArguments.ForTrace(byId));
        Assert.True(ControlArguments.DeployCheckUrls(["windows"]).HasNoValue);
        Assert.False(ControlArguments.IsWebAddress("ftp://app.iam.ge/version"));
        Assert.False(ControlArguments.IsWebAddress("/version"));
    }

    // --- making a recipe -----------------------------------------------------------------------------------------------

    [Fact]
    public void The_repository_is_the_tasks_one_or_the_named_one()
    {
        var recipe = DeployRecipes.Make(Work(Portal), [Page, Page], Maybe<string>.None, Build, Now).Value;
        Assert.Equal("appifysheets/iam.ge", recipe.Repository);
        Assert.Equal([Page], recipe.Urls);
        Assert.True(recipe.IsLive);
        Assert.Equal(Now, recipe.SetAt);

        // Pull requests in two repositories need --repo; the named one must hold one of them.
        Assert.Contains("--repo", DeployRecipes.Make(Work(Portal, Stacks), [Page], Maybe<string>.None, Build, Now).Error);
        Assert.Equal("appifysheets/stacks", DeployRecipes.Make(Work(Portal, Stacks), [Page], "AppifySheets/stacks", Build, Now).Value.Repository);
        Assert.Contains("no pull request in other/repo", DeployRecipes.Make(Work(Portal), [Page], "other/repo", Build, Now).Error);
        Assert.Contains("owner/name", DeployRecipes.Make(Work(Portal), [Page], "iam.ge", Build, Now).Error);
        // A deploy pull request is not what the page reports, so a task with only that has nothing to match.
        Assert.Equal(TaskBoard.NoPullRequestToDeploy,
            DeployRecipes.Make(Work() with { DeployPullRequests = [Stacks] }, [Page], Maybe<string>.None, Build, Now).Error);
    }

    [Fact]
    public void Deskbars_own_repository_and_a_bad_url_are_refused()
    {
        Assert.Equal(DeployRecipes.OwnRepositoryRefusal, DeployRecipes.Make(Work(Ours), [Page], Maybe<string>.None, Build, Now).Error);
        // Refused by name too, before the running build is known (review finding: a Debug build, or the first minute).
        Assert.Equal(DeployRecipes.OwnRepositoryRefusal, DeployRecipes.Make(Work(Ours), [Page], Maybe<string>.None, Maybe<RunningBuild>.None, Now).Error);
        // A running build of another repository (a fork) is its own as well.
        var fork = Work(new PullRequestLink("Someone", "DeskbarFork", 3));
        Assert.Equal(DeployRecipes.OwnRepositoryRefusal,
            DeployRecipes.Make(fork, [Page], Maybe<string>.None, Build with { Owner = "Someone", Repo = "DeskbarFork" }, Now).Error);
        Assert.Contains("not an absolute http(s) URL", DeployRecipes.Make(Work(Portal), ["app.iam.ge/version"], Maybe<string>.None, Build, Now).Error);
        Assert.Contains("at least one page", DeployRecipes.Make(Work(Portal), [], Maybe<string>.None, Build, Now).Error);
    }

    [Fact]
    public void The_words_are_pages_and_one_repository()
    {
        var words = DeployRecipes.Words([Page, "--repo", "AppifySheets/iam.ge", Page2]).Value;
        Assert.Equal([Page, Page2], words.Urls);
        Assert.Equal("AppifySheets/iam.ge", words.Repository.Value);
        Assert.True(DeployRecipes.Words([Page, "--repo"]).IsFailure);
        Assert.Contains("--every", DeployRecipes.Words([Page, "--every", "5"]).Error);
    }

    // Deskbar-reports #144: `--commit <sha>`, any number of them, lower case; a word that cannot be a commit is refused.
    [Fact]
    public void The_words_take_commits()
    {
        var words = DeployRecipes.Words([Page, "--commit", "98DCC4D", "--commit", "0123456789abcdef"]).Value;
        Assert.Equal([Page], words.Urls);
        Assert.Equal(["98dcc4d", "0123456789abcdef"], words.Commits);
        Assert.Empty(DeployRecipes.Words([Page]).Value.Commits);
        Assert.Contains("needs a commit", DeployRecipes.Words([Page, "--commit"]).Error);
        Assert.Contains("7 to 40 hex digits", DeployRecipes.Words([Page, "--commit", "2026.12.18.9"]).Error);
        Assert.Contains("7 to 40 hex digits", DeployRecipes.Words([Page, "--commit", "abc"]).Error);
        // The client's own read of the pages skips the commit, as it skips --repo's value.
        Assert.Equal([Page], ControlArguments.DeployCheckUrls(["task", "deploy-check", Page, "--commit", "98dcc4d", "--session", "s1"]).Value);
    }

    // Deskbar-reports #144: a pull request reported deployed before the hand-over is not evidence of this deploy; with
    // nothing else to wait for, the hand-over is refused unless it names the commit the deploy brings.
    [Fact]
    public void A_recipe_with_only_live_pull_requests_needs_a_commit()
    {
        var live = Work(Portal) with { Deployed = [new DeployedPullRequest(Portal.Key, Now.AddDays(-2), "nothing to deploy")] };
        Assert.Equal(DeployRecipes.AllLiveRefusal("appifysheets/iam.ge"), DeployRecipes.Make(live, [Page], Maybe<string>.None, Build, Now).Error);
        var pinned = DeployRecipes.Make(live, [Page], Maybe<string>.None, ["98DCC4D"], Build, Now).Value;
        Assert.Equal(["98dcc4d"], pinned.Commits);
        Assert.Empty(DeployRecipes.LinksOf(live, pinned));
        Assert.Equal($"Deskbar checks {Page} for this change (commit 98dcc4d) every 5 minutes.", DeployRecipes.SetLine(pinned));
        // A second pull request with no report is still something to wait for, and the only one the pages are asked about.
        var second = new PullRequestLink("AppifySheets", "iam.ge", 620);
        var both = live with { PullRequests = [Portal, second] };
        Assert.Equal([second], DeployRecipes.LinksOf(both, DeployRecipes.Make(both, [Page], Maybe<string>.None, Build, Now).Value));
        // A report stamped after the hand-over (the recipe's own match) does not take a pull request out of its recipe.
        var later = Work(Portal) with { Deployed = [new DeployedPullRequest(Portal.Key, Now.AddMinutes(5), "x")] };
        Assert.Equal([Portal], DeployRecipes.LinksOf(later, Recipe()));
    }

    // Review finding on Deskbar-reports #144: a named commit stands for one build, so a match confirms a deploy pull
    // request only when exactly one has ended with no deploy reported.
    [Fact]
    public void A_match_on_a_commit_confirms_only_the_one_ended_deploy_pull_request()
    {
        var api = new PullRequestLink("AppifySheets", "stacks", 13);
        var pinned = Recipe() with { Commits = ["98dcc4d"] };
        var one = Work(Portal) with { DeployPullRequests = [Stacks], DeployPullRequestsEnded = [Stacks.Key] };
        Assert.Equal([Stacks.Key], DeployRecipes.DeployKeysOf(one, pinned));
        Assert.Empty(DeployRecipes.DeployKeysOf(one, Recipe()));
        // Still open: it cannot run yet.
        Assert.Empty(DeployRecipes.DeployKeysOf(one with { DeployPullRequestsEnded = [] }, pinned));
        // Two ended pins: the commit stands for one of them, and which one is the session's to say.
        Assert.Empty(DeployRecipes.DeployKeysOf(one with { DeployPullRequests = [Stacks, api], DeployPullRequestsEnded = [Stacks.Key, api.Key] }, pinned));
        // One already reported is out of the count.
        var reported = one with
        {
            DeployPullRequests = [Stacks, api], DeployPullRequestsEnded = [Stacks.Key, api.Key],
            Deployed = [new DeployedPullRequest(api.Key, Now.AddDays(-1), "x")],
        };
        Assert.Equal([Stacks.Key], DeployRecipes.DeployKeysOf(reported, pinned));
    }

    [Fact]
    public void A_named_commit_must_be_held_by_every_page()
    {
        Result<PageLook> Pinned(string url, bool holds) =>
            new PageLook(new PageCommit(url, "f1dab20", Body), new Dictionary<string, Result<PullRequestArrival>>())
            { Pinned = new Dictionary<string, Result<bool>> { ["98dcc4d"] = holds } };

        var outcome = Assert.IsType<RecipeOutcome.Match>(DeployRecipes.Judge([], [Pinned(Page, true)], ["98dcc4d"], [Stacks.Key]));
        Assert.Equal($"Deskbar read {Body} at {Page}, which holds commit 98dcc4d", outcome.Evidence);
        // The deploy pull request the commit stands for is what the match confirms.
        Assert.Equal([Stacks.Key], outcome.Confirmed);
        Assert.IsType<RecipeOutcome.NotYet>(DeployRecipes.Judge([], [Pinned(Page, true), Pinned(Page2, false)], ["98dcc4d"], [Stacks.Key]));
        Assert.Contains("GitHub could not compare commit 98dcc4d",
            Assert.IsType<RecipeOutcome.Failure>(DeployRecipes.Judge([], [Looked(Page)], ["98dcc4d"], [])).Reason);
        // No pull request and no commit: nothing can ever show the deploy, a failure that drops the recipe in an hour.
        Assert.Equal(DeployRecipes.NothingLeftReason, Assert.IsType<RecipeOutcome.Failure>(DeployRecipes.Judge([], [Looked(Page)], [], [])).Reason);
    }

    // --- matching ------------------------------------------------------------------------------------------------------

    static Result<PageLook> Looked(string url, params (PullRequestLink Link, Result<PullRequestArrival> Answer)[] answers) =>
        new PageLook(new PageCommit(url, "f1dab20", Body), answers.ToDictionary(a => a.Link.Key, a => a.Answer));

    [Fact]
    public void A_page_matches_when_it_holds_every_merged_pull_request()
    {
        var second = new PullRequestLink("AppifySheets", "iam.ge", 620);
        var outcome = DeployRecipes.Judge([Portal, second], [Looked(Page, (Portal, Holds), (second, Holds))]);
        Assert.Equal($"Deskbar read {Body} at {Page}, which holds iam.ge PR #618 and iam.ge PR #620", Assert.IsType<RecipeOutcome.Match>(outcome).Evidence);

        // One closed without a merge is left out.
        Assert.IsType<RecipeOutcome.Match>(DeployRecipes.Judge([Portal, second], [Looked(Page, (Portal, Holds), (second, ClosedUnmerged))]));
        // One still open, one merged but not in the commit, or none merged at all: not yet.
        Assert.IsType<RecipeOutcome.NotYet>(DeployRecipes.Judge([Portal, second], [Looked(Page, (Portal, Holds), (second, StillOpen))]));
        Assert.IsType<RecipeOutcome.NotYet>(DeployRecipes.Judge([Portal], [Looked(Page, (Portal, NotYetThere))]));
        // Every one closed without a merge leaves nothing to wait for (review finding on Deskbar-reports #144): a failure, so
        // the recipe is dropped in an hour instead of sitting live for ever on a deploy the user owes.
        Assert.Equal(DeployRecipes.NothingLeftReason,
            Assert.IsType<RecipeOutcome.Failure>(DeployRecipes.Judge([Portal], [Looked(Page, (Portal, ClosedUnmerged))])).Reason);
        // Every page must hold it.
        Assert.IsType<RecipeOutcome.NotYet>(DeployRecipes.Judge([Portal], [Looked(Page, (Portal, Holds)), Looked(Page2, (Portal, NotYetThere))]));
    }

    [Fact]
    public void A_page_or_a_compare_that_fails_is_a_failure()
    {
        Assert.Equal("https://app.iam.ge/version answered 503",
            Assert.IsType<RecipeOutcome.Failure>(DeployRecipes.Judge([Portal], [Result.Failure<PageLook>("https://app.iam.ge/version answered 503")])).Reason);
        Assert.Contains("GitHub could not compare iam.ge PR #618 with f1dab20",
            Assert.IsType<RecipeOutcome.Failure>(DeployRecipes.Judge([Portal], [Looked(Page, (Portal, Result.Failure<PullRequestArrival>("404")))])).Reason);
    }

    // --- dropping ------------------------------------------------------------------------------------------------------

    static readonly IReadOnlyList<Result<PageLook>> NoPages = [];

    [Fact]
    public void Failures_for_an_hour_with_no_success_between_drop_the_recipe()
    {
        var failed = new RecipeOutcome.Failure("no answer");
        var first = DeployRecipes.After(Maybe<RecipeMemory>.None, Recipe(), owed: false, failed, NoPages, Now, Now);
        Assert.IsType<RecipeVerdict.Keep>(first.Verdict);
        Assert.Equal(Now, first.Memory.FailingSince);

        var almost = DeployRecipes.After(first.Memory, Recipe(), false, failed, NoPages, Now.AddMinutes(55), Now.AddMinutes(55));
        Assert.IsType<RecipeVerdict.Keep>(almost.Verdict);
        Assert.Equal("no answer", Assert.IsType<RecipeVerdict.Dropped>(
            DeployRecipes.After(almost.Memory, Recipe(), false, failed, NoPages, Now.AddMinutes(60), Now.AddMinutes(60)).Verdict).Reason);

        // A success between starts the run again.
        var success = DeployRecipes.After(almost.Memory, Recipe(), false, new RecipeOutcome.NotYet(), NoPages, Now.AddMinutes(58), Now.AddMinutes(58));
        Assert.Null(success.Memory.FailingSince);
        Assert.IsType<RecipeVerdict.Keep>(DeployRecipes.After(success.Memory, Recipe(), false, failed, NoPages, Now.AddMinutes(65), Now.AddMinutes(65)).Verdict);
    }

    [Fact]
    public void An_automatic_deploy_is_dropped_after_24_hours_and_an_owed_one_never()
    {
        var notYet = new RecipeOutcome.NotYet();
        Assert.IsType<RecipeVerdict.Keep>(DeployRecipes.After(Maybe<RecipeMemory>.None, Recipe(), false, notYet, NoPages, Now, Now.AddHours(24).AddMinutes(-1)).Verdict);
        Assert.Equal(DeployRecipes.NoMatchReason, Assert.IsType<RecipeVerdict.Dropped>(
            DeployRecipes.After(Maybe<RecipeMemory>.None, Recipe(), false, notYet, NoPages, Now, Now.AddHours(24)).Verdict).Reason);
        Assert.IsType<RecipeVerdict.Keep>(DeployRecipes.After(Maybe<RecipeMemory>.None, Recipe(), owed: true, notYet, NoPages, Now, Now.AddDays(5)).Verdict);
    }

    // The same commit asks GitHub nothing it already knows: a merged or closed answer is fixed, an open one holds while the
    // GitHub watch still knows the pull request open. A new commit, or a state that moved, is asked again.
    [Fact]
    public void An_answer_for_the_same_commit_is_reused_while_it_cannot_have_changed()
    {
        var memory = Maybe.From(new RecipeMemory(Now, null, ImmutableDictionary<string, PageLook>.Empty
            .SetItem(Page, Looked(Page, (Portal, NotYetThere), (Stacks, StillOpen)).Value)));

        Assert.Equal(NotYetThere, DeployRecipes.Reused(memory, Page, "f1dab20", Portal, Maybe<PullRequestState>.None).Value);
        Assert.True(DeployRecipes.Reused(memory, Page, "0a1b2c3", Portal, PullRequestState.Merged).HasNoValue);
        Assert.Equal(StillOpen, DeployRecipes.Reused(memory, Page, "f1dab20", Stacks, PullRequestState.Open).Value);
        Assert.True(DeployRecipes.Reused(memory, Page, "f1dab20", Stacks, PullRequestState.Merged).HasNoValue);
        Assert.True(DeployRecipes.Reused(memory, Page, "f1dab20", Stacks, Maybe<PullRequestState>.None).HasNoValue);
        Assert.True(DeployRecipes.Reused(memory, Page2, "f1dab20", Portal, Maybe<PullRequestState>.None).HasNoValue);
    }

    [Fact]
    public void Done_follows_a_match_only_for_a_deploy_hand_over_or_no_question()
    {
        Assert.True(DeployRecipes.FinishesOnMatch(Work(Portal)));
        Assert.True(DeployRecipes.FinishesOnMatch(Work(Portal) with { Status = TaskStatus.WaitingOnYou, Question = "Redeploy the portal", QuestionIsDeploy = true }));
        Assert.False(DeployRecipes.FinishesOnMatch(Work(Portal) with { Status = TaskStatus.WaitingOnYou, Question = "Pick a colour, then redeploy" }));
        Assert.False(DeployRecipes.FinishesOnMatch(Work(Portal) with { QuestionSetAside = "Pick a colour" }));
    }

    [Fact]
    public void Used_before_lists_the_pages_of_every_task_in_that_repository_latest_first()
    {
        var older = Work(Portal) with { Status = TaskStatus.Closed, DeployRecipe = Recipe(new DeployRecipeState.Matched(Now, "x"), Now.AddDays(-2)) with { Urls = [Page2] } };
        var newer = Work(Portal) with { DeployRecipe = Recipe() };
        var elsewhere = Work(Stacks) with { DeployRecipe = Recipe() with { Repository = "appifysheets/stacks", Urls = ["https://stacks.example/v"] } };

        Assert.Equal([Page, Page2], DeployRecipes.UsedBefore(new TaskBoard([older, newer, elsewhere]), "AppifySheets/iam.ge"));
        Assert.Empty(DeployRecipes.UsedBefore(new TaskBoard([older, newer]), "AppifySheets/other"));
    }

    [Fact]
    public void The_green_runs_nudge_offers_the_pages_used_before()
    {
        var merge = new FollowedMerge(Guid.NewGuid(), Portal, "abc1234", Now);
        var state = RepoWatchState.Empty with { Following = [merge] };
        RunFacts[] runs = [new("Build", "https://x/Build", true, "success")];

        Assert.EndsWith($"released, deployed, done. Used before in this repository: {Page}, {Page2} (hand one to Deskbar with task deploy-check -, the URL on stdin).",
            RepoWatch.Follow(state, merge, runs, Now.AddMinutes(5), [Page, Page2]).Nudges.Single().Text);
        Assert.EndsWith("released, deployed, done.", RepoWatch.Follow(state, merge, runs, Now.AddMinutes(5)).Nudges.Single().Text);
    }

    // --- the seams: no wake while a recipe is live, and back to a check once it is dropped ------------------------------

    static readonly IReadOnlyDictionary<string, PullRequestArrival> MergedFacts =
        new Dictionary<string, PullRequestArrival> { [Portal.Key] = new(PullRequestState.Merged, false) };

    [Fact]
    public void A_live_recipe_leaves_the_task_out_of_the_deploy_checks()
    {
        var waiting = Work(Portal) with { Status = TaskStatus.WaitingOnYou, Question = "Redeploy the portal", QuestionIsDeploy = true, WaitingSince = Now };
        Assert.True(DeployWaits.WaitsOnDeploy(waiting, MergedFacts, _ => false));
        Assert.False(DeployWaits.WaitsOnDeploy(waiting with { DeployRecipe = Recipe() }, MergedFacts, _ => false));
        // A matched one is history: the deploy is reported then, which ends the wait on its own.
        Assert.True(DeployWaits.WaitsOnDeploy(waiting with { DeployRecipe = Recipe(new DeployRecipeState.Matched(Now, "x")) }, MergedFacts, _ => false));
    }

    [Fact]
    public void A_dropped_recipe_waits_on_a_check_with_no_question_counted_from_the_drop()
    {
        var dropAt = Now.AddHours(1);
        var dropped = Work(Portal) with { DeployRecipe = Recipe(new DeployRecipeState.Dropped(dropAt, "no answer")) };

        Assert.True(DeployWaits.WaitsOnDeploy(dropped, MergedFacts, _ => false));
        Assert.Equal(dropAt, DeployWaits.ScheduleFrom(dropped));
        var step = DeployWaits.Step(new TaskBoard([dropped]), new HashSet<string>(), MergedFacts, _ => false, dropAt.AddMinutes(15),
            DeployWaits.CheckedAt([]), ImmutableDictionary<Guid, DateTimeOffset>.Empty);
        Assert.Equal([dropped.Id], step.Nudge);

        // A deploy reported since the drop ends it; one reported before does not count.
        Assert.False(DeployWaits.WaitsOnDeploy(dropped with { Deployed = [new DeployedPullRequest(Portal.Key, dropAt.AddMinutes(1), "seen")] }, MergedFacts, _ => false));
        Assert.True(DeployRecipes.DroppedUnreported(dropped with { Deployed = [new DeployedPullRequest(Stacks.Key, Now, "seen")] }).HasValue);

        // "Cannot tell" said since the hand-over ends it too, also while the recipe was still live (Deskbar-reports #185);
        // one from before the hand-over is older word than the page the session found, so the check still comes.
        TaskItem Unknown(DateTimeOffset at) => dropped with { DeployUnknown = new DeployUnknownReport(at, "no access") };
        Assert.False(DeployWaits.WaitsOnDeploy(Unknown(dropAt.AddMinutes(1)), MergedFacts, _ => false));
        Assert.False(DeployWaits.WaitsOnDeploy(Unknown(Now.AddMinutes(30)), MergedFacts, _ => false));
        Assert.True(DeployWaits.WaitsOnDeploy(Unknown(Now.AddMinutes(-30)), MergedFacts, _ => false));

        // The check tells the session what it handed over and why Deskbar gave up.
        var check = SessionBriefing.DeployCheck(dropped);
        Assert.Contains($"task deploy-check - --session <your session id>, the pages on stdin: {Page}; for appifysheets/iam.ge", check);
        Assert.Contains("it stopped checking: no answer.", check);
        // No question to settle, so no `task answered`.
        Assert.DoesNotContain("task answered", check);
        Assert.DoesNotContain("You handed this check", SessionBriefing.DeployCheck(Work(Portal)));
    }

    // Review finding: a dropped recipe brings the check to a task whose open question may be the user's on something else;
    // the check must not tell the session to settle it. A deploy hand-over is still answered, with a recipe or without.
    [Fact]
    public void The_dropped_recipes_check_answers_only_a_deploy_hand_over()
    {
        var dropped = Work(Portal) with
        {
            Status = TaskStatus.WaitingOnYou, Question = "Which colour for the column?", WaitingSince = Now,
            DeployRecipe = Recipe(new DeployRecipeState.Dropped(Now.AddHours(1), "no answer")),
        };
        Assert.True(DeployWaits.WaitsOnDeploy(dropped, MergedFacts, _ => false));
        var plain = SessionBriefing.DeployCheck(dropped);
        Assert.DoesNotContain("task answered", plain);
        Assert.Contains("Your question is not about this deploy: leave it to the user and do not settle it.", plain);

        var handOver = SessionBriefing.DeployCheck(dropped with { Question = "Redeploy the portal", QuestionIsDeploy = true });
        Assert.Contains("task answered --session <your session id>, then deskbar.cmd task deployed", handOver);
        Assert.DoesNotContain("Your question is not about this deploy", handOver);

        var asked = SessionBriefing.DeployCheck(Work(Portal) with { Status = TaskStatus.WaitingOnYou, Question = "Redeploy the portal", QuestionIsDeploy = true });
        Assert.Contains("The user may have deployed since you asked", asked);
        Assert.Contains("task answered --session <your session id>, then deskbar.cmd task deployed", asked);

        // Deskbar-reports #185: no check ever tells the session to settle a question asked without --deploy.
        var mentions = SessionBriefing.DeployCheck(Work(Portal) with { Status = TaskStatus.WaitingOnYou, Question = "Who fixes the gaps? The deploy is merged." });
        Assert.DoesNotContain("task answered", mentions);
    }

    [Fact]
    public void A_live_recipe_is_neither_asked_nor_handed_back_when_quiet()
    {
        var made = TaskBoard.Empty.Create("Portal: last seen", Maybe<Guid>.None, Live(), Now, Guid.NewGuid()).Value;
        var board = made.Board.AddPullRequest(made.Task.Id, Portal, Now).Value
            .SetDeployRecipe(made.Task.Id, Recipe(), "line", Now, Guid.NewGuid()).Value;
        var none = new HashSet<string>();

        var step = StalledTasks.Step(board, none, none, ImmutableDictionary<Guid, DateTimeOffset>.Empty, Now.AddMinutes(30));
        Assert.Empty(step.Nudge);
        Assert.Empty(StalledTasks.Step(board, none, none, step.LastBusy, Now.AddMinutes(40), step.Nudged).HandedBack);

        // Once dropped it is an ordinary quiet task again.
        var dropped = board.RecipeDropped(made.Task.Id, Now, "no answer", "line", Now, Guid.NewGuid());
        Assert.NotEmpty(StalledTasks.Step(dropped, none, none, ImmutableDictionary<Guid, DateTimeOffset>.Empty, Now.AddMinutes(30)).Nudge);
    }

    [Fact]
    public void A_live_recipe_is_not_noticed_of_another_tasks_deploy()
    {
        var waiting = Work(Portal);
        var reporter = Work(Portal);
        var before = new TaskBoard([waiting, reporter]);
        var after = before.MarkDeployed(reporter.Id, "2026.11.29.14-f1dab20 in the logs", Now).Value;
        Assert.Single(DeployNotices.For(before, after, reporter.Id, MergedFacts, _ => false));

        var recipeBefore = new TaskBoard([waiting with { DeployRecipe = Recipe() }, reporter]);
        var recipeAfter = recipeBefore.MarkDeployed(reporter.Id, "2026.11.29.14-f1dab20 in the logs", Now).Value;
        Assert.Empty(DeployNotices.For(recipeBefore, recipeAfter, reporter.Id, MergedFacts, _ => false));
        Assert.Equal(["appifysheets/iam.ge"], DeployNotices.Deployed(recipeBefore, recipeAfter, reporter.Id, MergedFacts, _ => false));
    }

    // --- tasks.json ----------------------------------------------------------------------------------------------------

    // Deskbar-reports #144: a recipe's named commits are kept, and left out of the file while there are none.
    [Fact]
    public void A_recipes_commits_round_trip_through_tasks_json()
    {
        var pinned = Work(Portal) with { DeployRecipe = Recipe() with { Commits = ["98dcc4d"] } };
        var store = new JsonTaskStore(dir);
        Assert.True(store.Save(new TaskBoard([pinned, Work(Portal) with { DeployRecipe = Recipe() }])).IsSuccess);
        Assert.Equal(["98dcc4d"], store.Load().Value.Tasks.Single(t => t.Id == pinned.Id).DeployRecipe.Value.Commits);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(Path.Combine(dir, "tasks.json")), "\"commits\""));
    }

    [Fact]
    public void A_recipe_round_trips_through_tasks_json_in_each_state()
    {
        var live = Work(Portal) with { DeployRecipe = Recipe() with { Urls = [Page, Page2] } };
        var matched = Work(Portal) with { DeployRecipe = Recipe(new DeployRecipeState.Matched(Now.AddHours(1), "Deskbar read x")) };
        var dropped = Work(Portal) with { DeployRecipe = Recipe(new DeployRecipeState.Dropped(Now.AddHours(2), DeployRecipes.NoMatchReason)) };
        var none = Work(Portal);
        var store = new JsonTaskStore(dir);

        Assert.True(store.Save(new TaskBoard([live, matched, dropped, none])).IsSuccess);
        var loaded = store.Load().Value.Tasks;

        DeployRecipe Of(TaskItem t) => loaded.Single(x => x.Id == t.Id).DeployRecipe.Value;
        Assert.Equal([Page, Page2], Of(live).Urls);
        Assert.Equal("appifysheets/iam.ge", Of(live).Repository);
        Assert.Equal(Now, Of(live).SetAt);
        Assert.IsType<DeployRecipeState.Live>(Of(live).State);
        Assert.Empty(Of(live).Commits);
        Assert.Equal(new DeployRecipeState.Matched(Now.AddHours(1), "Deskbar read x"), Of(matched).State);
        Assert.Equal(new DeployRecipeState.Dropped(Now.AddHours(2), DeployRecipes.NoMatchReason), Of(dropped).State);
        Assert.True(loaded.Single(x => x.Id == none.Id).DeployRecipe.HasNoValue);
        // Left out of the file while none.
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(Path.Combine(dir, "tasks.json")), "\"deployRecipe\"").Count);
    }

    [Fact]
    public void A_recipe_that_does_not_read_is_none_and_the_file_still_loads()
    {
        var store = new JsonTaskStore(dir);
        Assert.True(store.Save(new TaskBoard([Work(Portal) with { DeployRecipe = Recipe() }])).IsSuccess);
        var path = Path.Combine(dir, "tasks.json");
        var good = File.ReadAllText(path);

        foreach (var junk in new[] { "\"deployRecipe\": 5", "\"deployRecipe\": {\"urls\": [], \"repository\": \"a/b\", \"setAt\": \"2026-11-29T10:00:00Z\"}",
                     "\"deployRecipe\": {\"urls\": [\"https://a/v\"], \"repository\": \"a/b\", \"setAt\": \"2026-11-29T10:00:00Z\", \"state\": \"paused\"}" })
        {
            var start = good.IndexOf("\"deployRecipe\"", StringComparison.Ordinal);
            var end = good.IndexOf('}', start) + 1;
            File.WriteAllText(path, good[..start] + junk + good[end..]);
            var loaded = new JsonTaskStore(dir).Load();
            Assert.True(loaded.IsSuccess, loaded.IsFailure ? loaded.Error : "");
            Assert.True(loaded.Value.Tasks.Single().DeployRecipe.HasNoValue);
        }
    }

    // Deskbar-reports #127: the scheduled deploy check offers the hand-over to `task deploy-check`, but only where a match
    // settles the question and wakes the session (review finding): a plain question a match leaves standing is the
    // session's to check and settle itself.
    [Fact]
    public void The_deploy_check_offers_the_hand_over_only_where_a_match_finishes_the_task()
    {
        const string HandOver = "hand the check to Deskbar instead";
        Assert.Contains(HandOver, SessionBriefing.DeployCheck(Work(Portal) with { Status = TaskStatus.WaitingOnYou, Question = "Redeploy the portal", QuestionIsDeploy = true }));
        Assert.DoesNotContain(HandOver, SessionBriefing.DeployCheck(Work(Portal) with { Status = TaskStatus.WaitingOnYou, Question = "Redeploy the portal" }));
    }

    // --- the watch and TaskService -------------------------------------------------------------------------------------

    sealed class MemoryStore : ITaskStore
    {
        public TaskBoard Stored { get; set; } = TaskBoard.Empty;

        public Result<TaskBoard> Load() => Stored;

        public Result Save(TaskBoard board) => Result.Success();
    }

    // A TaskService with one task (session s1, the portal's pull request recorded), the watch over it with fake pages and a
    // fake GitHub, and every observable that could wake a session recorded.
    sealed class Watch : IDisposable
    {
        public TestScheduler Clock { get; } = new();
        public Dictionary<string, Result<string>> Pages { get; } = [];
        public Dictionary<string, Result<PullRequestArrival>> GitHub { get; } = [];
        // Whether the page's commit holds a recipe's named commit, by that commit (Deskbar-reports #144).
        public Dictionary<string, Result<bool>> Pins { get; } = [];
        public List<(string Repository, string Commit, string PageCommit)> Pinned { get; } = [];
        public List<string> Read { get; } = [];
        public List<(string Key, Maybe<string> Commit)> Compared { get; } = [];
        public List<string> Wakes { get; } = [];
        public List<WatchNudge> Nudges { get; } = [];
        public List<string> Traced { get; } = [];
        // Pull requests whose compare throws instead of answering, and what runs inside a page's read (a look is out then).
        public HashSet<string> Throws { get; } = [];
        public Action<string>? OnRead { get; set; }
        public TaskService Tasks { get; }
        public Guid Id { get; }
        DeployRecipeWatch? watcher;
        readonly List<IDisposable> subscriptions = [];

        public Watch(params PullRequestLink[] links)
        {
            Clock.AdvanceTo(Now.UtcTicks);
            Tasks = new TaskService(new MemoryStore(), () => Clock.Now, trace: Traced.Add);
            Tasks.Load();
            var made = Tasks.Create("Portal: last seen", Maybe<Guid>.None, Tasks.NewSession("s1", @"C:\repos\iam.ge")).Value;
            Id = made.Id;
            (links.Length == 0 ? [Portal] : links).ToList().ForEach(l => Tasks.AddPullRequest(Id, l));
            subscriptions.Add(Tasks.WatchNudges.Subscribe(n => Wakes.Add($"watch nudge {n.TaskId}")));
            subscriptions.Add(Tasks.WatchNudges.Subscribe(Nudges.Add));
            subscriptions.Add(Tasks.DeployChecks.Subscribe(id => Wakes.Add($"deploy check {id}")));
            subscriptions.Add(Tasks.StalledNudges.Subscribe(id => Wakes.Add($"stalled {id}")));
            subscriptions.Add(Tasks.DeployNoticed.Subscribe(n => Wakes.Add($"deploy notice {n.TaskId}")));
            subscriptions.Add(Tasks.Commented.Subscribe(c => Wakes.Add($"comment {c.TaskId}")));
            subscriptions.Add(Tasks.Reevaluations.Subscribe(id => Wakes.Add($"reevaluate {id}")));
            subscriptions.Add(Tasks.Regenerations.Subscribe(id => Wakes.Add($"regenerate {id}")));
        }

        public void Start() =>
            watcher = new DeployRecipeWatch(Tasks,
                url =>
                {
                    Read.Add(url);
                    OnRead?.Invoke(url);
                    return System.Threading.Tasks.Task.FromResult(Pages.TryGetValue(url, out var body) ? body : Result.Failure<string>("answered 404 Not Found"));
                },
                (link, commit) =>
                {
                    Compared.Add((link.Key, commit));
                    if (Throws.Contains(link.Key)) throw new InvalidOperationException("gh crashed");
                    return System.Threading.Tasks.Task.FromResult(GitHub.TryGetValue(link.Key, out var answer) ? answer : Result.Failure<PullRequestArrival>("unknown"));
                },
                Clock, System.Reactive.Concurrency.Scheduler.Immediate, Traced.Add,
                (repository, commit, pageCommit) =>
                {
                    Pinned.Add((repository, commit, pageCommit));
                    return System.Threading.Tasks.Task.FromResult(Pins.TryGetValue(commit, out var answer) ? answer : Result.Failure<bool>("unknown"));
                });

        public TaskItem Task => Tasks.Board.Tasks.Single(t => t.Id == Id);

        public void Dispose()
        {
            watcher?.Dispose();
            subscriptions.ForEach(s => s.Dispose());
        }
    }

    [Fact]
    public void A_match_reports_the_deploy_settles_the_hand_over_and_wakes_the_session_once_to_finish()
    {
        using var watch = new Watch();
        Assert.True(watch.Tasks.Ask(watch.Id, "Redeploy the portal stack", "s1", deploy: true).IsSuccess);
        Assert.True(watch.Tasks.SetDeployRecipe(watch.Id, [Page], Maybe<string>.None).IsSuccess);
        // The line a session leaves when it hands the deploy over (Deskbar task c8383208): it must not outlive the deploy.
        Assert.True(watch.Tasks.SetStatusLine(watch.Id, "Released; waits for the portal redeploy").IsSuccess);
        Assert.Contains(watch.Task.Comments, c => c.ByDeskbar && c.Markdown == $"Deskbar checks {Page} for this change every 5 minutes.");
        watch.Pages[Page] = $"<html>{Body}</html>";
        watch.GitHub[Portal.Key] = Holds;

        watch.Start();
        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        var task = watch.Task;
        // Deskbar-reports #131: not done by Deskbar; its session finishes it, since its description may hold a step after
        // the deploy.
        Assert.NotEqual(TaskStatus.Done, task.Status);
        Assert.True(task.Question.HasNoValue);
        Assert.Equal($"Deskbar read {Body} at {Page}, which holds iam.ge PR #618", task.Deployed.Single().Note);
        Assert.Equal($"Live in {Body}", task.StatusLine);
        Assert.IsType<DeployRecipeState.Matched>(task.DeployRecipe.Value.State);
        Assert.Contains(task.Comments, c => c.ByDeskbar && c.Markdown.EndsWith("Marked deployed. Its session is woken to finish the task.", StringComparison.Ordinal));
        Assert.All(task.Comments.Where(c => c.Asks), c => Assert.True(c.Settled.HasValue));
        Assert.Equal(new[] { (Portal.Key, Maybe.From("f1dab20")) }, watch.Compared);
        // One wake, after the match, and no other road (no deploy check, no stall ask, no comment): it starts a session if
        // none runs, and carries what the pages showed for the user if none can start.
        Assert.Equal([$"watch nudge {watch.Id}"], watch.Wakes);
        var nudge = watch.Nudges.Single();
        Assert.Contains("Deskbar has reported it deployed", nudge.Text, StringComparison.Ordinal);
        Assert.Contains("task done", nudge.Text, StringComparison.Ordinal);
        Assert.True(nudge.StartsNew);
        Assert.Equal($"Live in {Body}", nudge.Outcome);
        Assert.Contains("Deskbar has reported it deployed", nudge.StartedNewLine, StringComparison.Ordinal);
    }

    // Deskbar-reports #144, as reported: the task's code pull request was reported deployed days before; the session asked
    // for a redeploy of a stacks pull request pinning a newer build and handed the check over with that build's commit.
    // The page still shows the old version, which holds the old pull request: no match until it holds the pinned commit.
    [Fact]
    public void A_redeploy_waits_for_the_commit_its_deploy_pull_request_pins()
    {
        using var watch = new Watch();
        Assert.True(watch.Tasks.MarkDeployed(watch.Id, "nothing to deploy: skill text").IsSuccess);
        watch.Clock.AdvanceBy(TimeSpan.FromMinutes(1).Ticks);
        Assert.True(watch.Tasks.AddDeployPullRequest(watch.Id, Stacks).IsSuccess);
        Assert.True(watch.Tasks.Ask(watch.Id, "Redeploy stacks #12", "s1", deploy: true).IsSuccess);
        // Without the commit there is nothing to wait for.
        Assert.Contains("--commit", watch.Tasks.SetDeployRecipe(watch.Id, [Page], Maybe<string>.None).Error);
        Assert.True(watch.Tasks.SetDeployRecipe(watch.Id, [Page], Maybe<string>.None, ["98dcc4d"]).IsSuccess);
        watch.Pages[Page] = "2026.12.17.98-6216bee";
        watch.GitHub[Portal.Key] = Holds;
        watch.Pins["98dcc4d"] = false;

        watch.Start();
        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        // The old version: the hand-over stands, the old pull request is not even asked about.
        Assert.True(watch.Task.Question.HasValue);
        Assert.True(watch.Task.HasLiveRecipe);
        Assert.Empty(watch.Compared);
        Assert.Equal([("appifysheets/iam.ge", "98dcc4d", "6216bee")], watch.Pinned);

        // The redeploy lands.
        watch.Pages[Page] = "2026.12.18.9-98dcc4d";
        watch.Pins["98dcc4d"] = true;
        watch.Clock.AdvanceBy(DeployRecipes.Every.Ticks);

        var task = watch.Task;
        Assert.True(task.Question.HasNoValue);
        Assert.Equal("Deskbar read 2026.12.18.9-98dcc4d at https://app.iam.ge/version, which holds commit 98dcc4d",
            Assert.IsType<DeployRecipeState.Matched>(task.DeployRecipe.Value.State).Evidence);
        // The stacks pull request was never heard to end here, so the match does not claim it (DeployKeysOf).
        Assert.DoesNotContain(task.Deployed, d => d.Key == Stacks.Key);
        // The code pull request keeps its own, earlier report.
        Assert.Equal("nothing to deploy: skill text", task.Deployed.Single(d => d.Key == Portal.Key).Note);
    }

    // Deskbar-reports #131: only a task no Claude session ever worked on is still marked done by the match itself.
    [Fact]
    public void A_match_on_a_task_with_no_session_marks_it_done_waking_nobody()
    {
        using var watch = new Watch();
        var note = watch.Tasks.AddNote("Portal: export", Maybe<Guid>.None).Value;
        Assert.True(watch.Tasks.AddPullRequest(note.Id, Portal).IsSuccess);
        Assert.True(watch.Tasks.SetDeployRecipe(note.Id, [Page2], Maybe<string>.None).IsSuccess);
        watch.Pages[Page2] = Body;
        watch.GitHub[Portal.Key] = Holds;

        watch.Start();
        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        var task = watch.Tasks.Board.Tasks.Single(t => t.Id == note.Id);
        Assert.Equal(TaskStatus.Done, task.Status);
        Assert.Contains(task.Comments, c => c.ByDeskbar && c.Markdown.EndsWith("Marked deployed and done.", StringComparison.Ordinal));
        Assert.DoesNotContain($"watch nudge {note.Id}", watch.Wakes);
    }

    [Theory]
    [InlineData(new[] { "2026.12.15.59-c453122" }, 0, "Live in 2026.12.15.59-c453122")]
    [InlineData(new[] { "2026.12.15.59-c453122", "2026.12.15.13-34c50cb" }, 0, "Live in 2026.12.15.59-c453122, 2026.12.15.13-34c50cb")]
    [InlineData(new[] { "2026.12.15.59-c453122" }, 1, "Live in 2026.12.15.59-c453122; 1 more to deploy")]
    public void A_match_leaves_a_status_line_naming_what_the_pages_showed(string[] shown, int waiting, string line) =>
        Assert.Equal(line, DeployRecipes.LiveLine(shown, Enumerable.Repeat(Stacks, waiting).ToArray()));

    [Fact]
    public void A_plain_question_stays_with_the_session_after_a_match()
    {
        using var watch = new Watch();
        Assert.True(watch.Tasks.Ask(watch.Id, "Which colour for the column, then redeploy?", "s1").IsSuccess);
        Assert.True(watch.Tasks.SetDeployRecipe(watch.Id, [Page], Maybe<string>.None).IsSuccess);
        watch.Pages[Page] = Body;
        watch.GitHub[Portal.Key] = Holds;

        watch.Start();
        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        Assert.Equal(TaskStatus.WaitingOnYou, watch.Task.Status);
        Assert.Equal("Which colour for the column, then redeploy?", watch.Task.Question.Value);
        Assert.Single(watch.Task.Deployed);
        Assert.Empty(watch.Wakes);
    }

    [Fact]
    public void Not_yet_is_looked_at_again_every_5_minutes_and_a_known_answer_is_not_asked_again()
    {
        using var watch = new Watch();
        Assert.True(watch.Tasks.SetDeployRecipe(watch.Id, [Page], Maybe<string>.None).IsSuccess);
        watch.Pages[Page] = Body;
        watch.GitHub[Portal.Key] = NotYetThere;

        watch.Start();
        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.Single(watch.Read);
        Assert.Single(watch.Compared);

        watch.Clock.AdvanceBy(TimeSpan.FromMinutes(4).Ticks);
        Assert.Single(watch.Read);

        // The page still says the same commit: the merged answer cannot have changed, so GitHub is not asked again.
        watch.Clock.AdvanceBy(TimeSpan.FromMinutes(1).Ticks);
        Assert.Equal(2, watch.Read.Count);
        Assert.Single(watch.Compared);

        // A new commit is asked, and it matches.
        watch.Pages[Page] = "2026.11.29.15-0a1b2c3";
        watch.GitHub[Portal.Key] = Holds;
        watch.Clock.AdvanceBy(TimeSpan.FromMinutes(5).Ticks);
        Assert.Equal(2, watch.Compared.Count);
        Assert.IsType<DeployRecipeState.Matched>(watch.Task.DeployRecipe.Value.State);
        Assert.Equal([$"watch nudge {watch.Id}"], watch.Wakes);
    }

    [Fact]
    public void An_hour_of_failures_drops_the_recipe_with_a_thread_line()
    {
        using var watch = new Watch();
        Assert.True(watch.Tasks.SetDeployRecipe(watch.Id, [Page], Maybe<string>.None).IsSuccess);

        watch.Start();
        // A second past each tick, as the other tests step, so the tick at the hour is behind the clock.
        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        watch.Clock.AdvanceBy(TimeSpan.FromMinutes(59).Ticks);
        Assert.True(watch.Task.HasLiveRecipe);

        watch.Clock.AdvanceBy(TimeSpan.FromMinutes(1).Ticks);
        var dropped = Assert.IsType<DeployRecipeState.Dropped>(watch.Task.DeployRecipe.Value.State);
        Assert.Equal($"{Page} answered 404 Not Found", dropped.Reason);
        Assert.Contains(watch.Task.Comments, c => c.ByDeskbar && c.Markdown == $"Deskbar stopped checking {Page}: {Page} answered 404 Not Found.");
        Assert.Equal(TaskStatus.InProgress, watch.Task.Status);
        // Nothing more is read once it is dropped.
        var reads = watch.Read.Count;
        watch.Clock.AdvanceBy(TimeSpan.FromMinutes(30).Ticks);
        Assert.Equal(reads, watch.Read.Count);
        Assert.Empty(watch.Wakes);
    }

    [Fact]
    public void An_automatic_deploy_with_no_match_is_dropped_after_24_hours()
    {
        using var watch = new Watch();
        Assert.True(watch.Tasks.SetDeployRecipe(watch.Id, [Page], Maybe<string>.None).IsSuccess);
        watch.Pages[Page] = Body;
        watch.GitHub[Portal.Key] = StillOpen;

        watch.Start();
        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        watch.Clock.AdvanceBy(TimeSpan.FromHours(23).Ticks);
        Assert.True(watch.Task.HasLiveRecipe);
        watch.Clock.AdvanceBy(TimeSpan.FromHours(1).Ticks);
        Assert.Equal(DeployRecipes.NoMatchReason, Assert.IsType<DeployRecipeState.Dropped>(watch.Task.DeployRecipe.Value.State).Reason);
    }

    // The check with no recipe, through TaskService: at the cap (ClaudeSessions.AtCap, passed as holdAsks) it is held with
    // the stalled ask, and the slot goes out on the first poll under the cap (DeployWaits' A SLOT IS HELD, 2026-11-29).
    [Fact]
    public void A_deploy_check_due_at_the_cap_goes_out_on_the_first_poll_under_it()
    {
        using var watch = new Watch();
        var none = new HashSet<string>();
        watch.Tasks.Stalled(none, none);
        Assert.True(watch.Tasks.Ask(watch.Id, "Redeploy the portal stack", "s1", deploy: true).IsSuccess);
        watch.Tasks.Arrived(Build, new Dictionary<string, PullRequestArrival> { [Portal.Key] = new(PullRequestState.Merged, false) });

        watch.Clock.AdvanceBy(TimeSpan.FromMinutes(16).Ticks);
        watch.Tasks.Stalled(none, none, holdAsks: true);
        Assert.DoesNotContain($"deploy check {watch.Id}", watch.Wakes);

        watch.Clock.AdvanceBy(TimeSpan.FromMinutes(5).Ticks);
        watch.Tasks.Stalled(none, none);
        Assert.Equal(1, watch.Wakes.Count(w => w == $"deploy check {watch.Id}"));
    }

    // Another task's deploy report of the recipe's repository does not wake this task's session (no DeployNotice), and its
    // recipe is looked at on the next tick instead of five minutes later.
    [Fact]
    public void Another_tasks_deploy_report_makes_the_watch_look_at_once()
    {
        using var watch = new Watch();
        var other = watch.Tasks.Create("Portal: export", Maybe<Guid>.None, watch.Tasks.NewSession("s2", @"C:\repos\iam.ge")).Value;
        Assert.True(watch.Tasks.AddPullRequest(other.Id, new PullRequestLink("AppifySheets", "iam.ge", 619)).IsSuccess);
        watch.Tasks.Arrived(Build, new Dictionary<string, PullRequestArrival>
        {
            [Portal.Key] = new(PullRequestState.Merged, false),
            ["appifysheets/iam.ge#619"] = new(PullRequestState.Merged, false),
        });
        Assert.True(watch.Tasks.SetDeployRecipe(watch.Id, [Page], Maybe<string>.None).IsSuccess);
        watch.Pages[Page] = Body;
        watch.GitHub[Portal.Key] = NotYetThere;
        watch.Start();
        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.Single(watch.Read);

        Assert.True(watch.Tasks.MarkDeployed(other.Id, "2026.11.29.15-0a1b2c3 in the logs").IsSuccess);
        watch.Pages[Page] = "2026.11.29.15-0a1b2c3";
        watch.GitHub[Portal.Key] = Holds;
        watch.Clock.AdvanceBy(TimeSpan.FromMinutes(1).Ticks);

        Assert.Equal(2, watch.Read.Count);
        Assert.IsType<DeployRecipeState.Matched>(watch.Task.DeployRecipe.Value.State);
        // The other task's deploy report did not wake this one; only the match's own nudge did.
        Assert.Equal([$"watch nudge {watch.Id}"], watch.Wakes);
    }

    // A question Deskbar settles by a merge on a task whose deploy it checks itself is settled on the board, and its
    // session is not woken to hear it (task 30a1e404, NO WAKES in TaskService).
    [Fact]
    public void A_settled_merge_question_wakes_no_session_while_a_recipe_is_live()
    {
        using var watch = new Watch();
        Assert.True(watch.Tasks.Ask(watch.Id, $"Merge [iam.ge #618]({Portal.Url})", "s1").IsSuccess);
        Assert.True(watch.Tasks.SetDeployRecipe(watch.Id, [Page], Maybe<string>.None).IsSuccess);

        watch.Tasks.SettleQuestion(new Settlement(watch.Id, watch.Task.Question.Value, "Merged.", [(Portal, PullRequestState.Merged)]));

        Assert.True(watch.Task.Question.HasNoValue);
        Assert.Empty(watch.Wakes);
    }

    // Deskbar-reports #217: settling records nothing, and a recipe waits only for recorded pull requests, so a merge no task
    // records is told to the session even while the recipe is live.
    [Fact]
    public void A_settled_merge_no_task_records_is_told_while_a_recipe_is_live()
    {
        using var watch = new Watch();
        var stranger = Portal with { Number = Portal.Number + 1000 };
        Assert.True(watch.Tasks.Ask(watch.Id, $"Merge [iam.ge]({stranger.Url})", "s1").IsSuccess);
        Assert.True(watch.Tasks.SetDeployRecipe(watch.Id, [Page], Maybe<string>.None).IsSuccess);

        watch.Tasks.SettleQuestion(new Settlement(watch.Id, watch.Task.Question.Value, "Merged.", [(stranger, PullRequestState.Merged)]));

        Assert.Equal([$"watch nudge {watch.Id}"], watch.Wakes);
        Assert.DoesNotContain(watch.Task.PullRequests, p => p.Key == stranger.Key);
    }

    // Review finding: a pull request closed without a merge is news the recipe cannot act on, so its session still hears it.
    [Fact]
    public void A_settled_question_still_tells_a_close_while_a_recipe_is_live()
    {
        using var watch = new Watch();
        Assert.True(watch.Tasks.Ask(watch.Id, $"Merge [iam.ge #618]({Portal.Url})", "s1").IsSuccess);
        Assert.True(watch.Tasks.SetDeployRecipe(watch.Id, [Page], Maybe<string>.None).IsSuccess);

        watch.Tasks.SettleQuestion(new Settlement(watch.Id, watch.Task.Question.Value, "Closed.", [(Portal, PullRequestState.Closed)]));

        Assert.Equal([$"watch nudge {watch.Id}"], watch.Wakes);
    }

    // Review finding: a match used to report EVERY unreported pull request of the task deployed (MarkDeployed), other
    // repositories' and deploy pull requests included, notice their repositories' waiting tasks, and finish the task. Now
    // only what the page confirmed is reported, only its repository is noticed, and the task is finished only when no
    // merged pull request of it is left without a deploy report.
    [Fact]
    public void A_match_reports_only_what_the_page_confirmed_and_finishes_only_when_nothing_else_waits()
    {
        using var watch = new Watch(Portal, Stacks);
        Assert.True(watch.Tasks.AddDeployPullRequest(watch.Id, new PullRequestLink("AppifySheets", "stacks", 14)).IsSuccess);
        // Another task waits on a deploy of the stacks repository: a page of iam.ge says nothing about it.
        var stacksWaiter = watch.Tasks.Create("Stacks: image tags", Maybe<Guid>.None, watch.Tasks.NewSession("s3", @"C:\repos\stacks")).Value;
        var stacks13 = new PullRequestLink("AppifySheets", "stacks", 13);
        Assert.True(watch.Tasks.AddPullRequest(stacksWaiter.Id, stacks13).IsSuccess);
        var facts = new Dictionary<string, PullRequestArrival>
        {
            [Stacks.Key] = new(PullRequestState.Merged, false),
            [stacks13.Key] = new(PullRequestState.Merged, false),
        };
        watch.Tasks.Arrived(Build, facts);
        Assert.True(watch.Tasks.Ask(watch.Id, "Redeploy the portal stack", "s1", deploy: true).IsSuccess);
        Assert.True(watch.Tasks.SetDeployRecipe(watch.Id, [Page], "AppifySheets/iam.ge").IsSuccess);
        watch.Pages[Page] = Body;
        watch.GitHub[Portal.Key] = Holds;

        watch.Start();
        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        var task = watch.Task;
        Assert.Equal([Portal.Key], task.Deployed.Select(d => d.Key));
        Assert.True(task.AwaitsDeploy);
        Assert.Contains(task.Comments, c => c.ByDeskbar && c.Markdown.EndsWith("Marked deployed. Not done yet: no deploy is reported for stacks PR #12.", StringComparison.Ordinal));
        Assert.IsType<DeployRecipeState.Matched>(task.DeployRecipe.Value.State);
        // Nobody was woken: not this task, not the stacks task.
        Assert.Empty(watch.Wakes);

        // With the stacks pull request open instead (nothing of it can run), the same match finishes the task.
        using var second = new Watch(Portal, Stacks);
        second.Tasks.Arrived(Build, new Dictionary<string, PullRequestArrival> { [Stacks.Key] = new(PullRequestState.Open, false) });
        Assert.True(second.Tasks.Ask(second.Id, "Redeploy the portal stack", "s1", deploy: true).IsSuccess);
        Assert.True(second.Tasks.SetDeployRecipe(second.Id, [Page], "AppifySheets/iam.ge").IsSuccess);
        second.Pages[Page] = Body;
        second.GitHub[Portal.Key] = Holds;
        second.Start();
        second.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.IsType<DeployRecipeState.Matched>(second.Task.DeployRecipe.Value.State);
        Assert.True(second.Task.Question.HasNoValue);
        Assert.Equal([Portal.Key], second.Task.Deployed.Select(d => d.Key));
        Assert.Equal([$"watch nudge {second.Id}"], second.Wakes);
    }

    // Deskbar-reports #157, as reported: the session handed over the redeploy of a merged stacks pull request with a recipe
    // naming no commit. The page holds the code pull request, so the match reports that one, but the stacks pull request
    // has no report, and DeployWaits still counts it. The match used to call the task finished and wake its session to
    // close it, after which every question that mentioned a deploy was woken to check one. Now the match leaves it
    // unfinished, says which deploy pull request is unreported, and the hand-over stands for DeployWaits' check.
    [Fact]
    public void A_match_with_a_merged_deploy_pull_request_unreported_does_not_finish_the_task()
    {
        using var watch = new Watch();
        Assert.True(watch.Tasks.AddDeployPullRequest(watch.Id, Stacks).IsSuccess);
        // The repository watch saw the stacks pull request merge (task 1565789d, DeployPullRequestsEnded).
        watch.Tasks.Watched(new RepoWatchStep(RepoWatchState.Empty, []) { DeployEnded = [new DeployEnd(watch.Id, Stacks.Key)] });
        Assert.True(watch.Tasks.Ask(watch.Id, "Redeploy the portal stack", "s1", deploy: true).IsSuccess);
        Assert.True(watch.Tasks.SetDeployRecipe(watch.Id, [Page], Maybe<string>.None).IsSuccess);
        watch.Pages[Page] = Body;
        watch.GitHub[Portal.Key] = Holds;

        watch.Start();
        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        var task = watch.Task;
        Assert.IsType<DeployRecipeState.Matched>(task.DeployRecipe.Value.State);
        Assert.Equal([Portal.Key], task.Deployed.Select(d => d.Key));
        Assert.True(task.AwaitsDeploy);
        Assert.Contains(task.Comments, c => c.ByDeskbar && c.Markdown.EndsWith("Marked deployed. Not done yet: no deploy is reported for stacks PR #12.", StringComparison.Ordinal));
        // No finish nudge: the session is not told the task is done while DeployWaits still counts the stacks pull request.
        Assert.Empty(watch.Wakes);
        Assert.True(DeployWaits.WaitsOnDeploy(task, new Dictionary<string, PullRequestArrival>(), _ => false));

        // The session's own report then covers it, and nothing waits any more.
        Assert.True(watch.Tasks.MarkDeployed(watch.Id, "the portal runs 2026.11.29.14").IsSuccess);
        Assert.Empty(DeployRecipes.Unreported(watch.Task, new Dictionary<string, PullRequestArrival>(), _ => false));
        Assert.False(DeployWaits.WaitsOnDeploy(watch.Task, new Dictionary<string, PullRequestArrival>(), _ => false));
    }

    [Fact]
    public void Unreported_counts_ended_deploy_pull_requests_unless_closed_unmerged()
    {
        var task = Work(Portal) with
        {
            Deployed = [new DeployedPullRequest(Portal.Key, Now, "seen")],
            DeployPullRequests = [Stacks],
        };
        bool None(PullRequestLink _) => false;

        // Open (never heard to end): nothing of it can run yet.
        Assert.Empty(DeployRecipes.Unreported(task, new Dictionary<string, PullRequestArrival>(), None));
        var ended = task with { DeployPullRequestsEnded = [Stacks.Key] };
        Assert.Equal([Stacks], DeployRecipes.Unreported(ended, new Dictionary<string, PullRequestArrival>(), None));
        Assert.Empty(DeployRecipes.Unreported(ended, new Dictionary<string, PullRequestArrival> { [Stacks.Key] = ClosedUnmerged }, None));
        Assert.Empty(DeployRecipes.Unreported(ended with { Deployed = [.. ended.Deployed, new DeployedPullRequest(Stacks.Key, Now, "x")] },
            new Dictionary<string, PullRequestArrival>(), None));
    }

    [Fact]
    public void Unreported_counts_merged_and_unknown_pull_requests_of_every_repository_but_deskbars()
    {
        var task = Work(Portal, Stacks, Ours) with { Deployed = [new DeployedPullRequest(Portal.Key, Now, "seen")] };
        bool Own(PullRequestLink l) => l.Repo == "Deskbar";

        Assert.Equal([Stacks], DeployRecipes.Unreported(task, new Dictionary<string, PullRequestArrival>(), Own));
        Assert.Equal([Stacks], DeployRecipes.Unreported(task, new Dictionary<string, PullRequestArrival> { [Stacks.Key] = Holds }, Own));
        Assert.Empty(DeployRecipes.Unreported(task, new Dictionary<string, PullRequestArrival> { [Stacks.Key] = StillOpen }, Own));
        Assert.Empty(DeployRecipes.Unreported(task, new Dictionary<string, PullRequestArrival> { [Stacks.Key] = ClosedUnmerged }, Own));
    }

    // Review finding: a look that throws used to end the whole tick's Concat, so the recipes after it were skipped and its
    // own failure never counted toward the hour. Each recipe's look now catches its own.
    [Fact]
    public void A_look_that_throws_is_that_recipes_failure_and_the_next_recipe_is_still_looked_at()
    {
        using var watch = new Watch();
        var pr619 = new PullRequestLink("AppifySheets", "iam.ge", 619);
        var other = watch.Tasks.Create("Portal: export", Maybe<Guid>.None, watch.Tasks.NewSession("s2", @"C:\repos\iam.ge")).Value;
        Assert.True(watch.Tasks.AddPullRequest(other.Id, pr619).IsSuccess);
        Assert.True(watch.Tasks.SetDeployRecipe(watch.Id, [Page], Maybe<string>.None).IsSuccess);
        Assert.True(watch.Tasks.SetDeployRecipe(other.Id, [Page2], Maybe<string>.None).IsSuccess);
        watch.Pages[Page] = Body;
        watch.Pages[Page2] = Body;
        watch.Throws.Add(Portal.Key);
        watch.GitHub[pr619.Key] = Holds;

        watch.Start();
        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        Assert.IsType<DeployRecipeState.Matched>(watch.Tasks.Board.Tasks.Single(t => t.Id == other.Id).DeployRecipe.Value.State);
        Assert.True(watch.Task.HasLiveRecipe);
        Assert.Contains(watch.Traced, line => line.Contains("the look threw: gh crashed", StringComparison.Ordinal));

        // And its failures run toward the hour that drops it. The other task's match reported a deploy of iam.ge, which
        // hinted this recipe into a look at minute 1, so its looks fall at 6, 11, ... 61: the drop comes at 61.
        watch.Clock.AdvanceBy(TimeSpan.FromMinutes(61).Ticks);
        Assert.Equal("the look threw: gh crashed", Assert.IsType<DeployRecipeState.Dropped>(watch.Task.DeployRecipe.Value.State).Reason);
    }

    // Review finding: a deploy hint that arrived while its recipe was being looked at was lost, since the look wrote its
    // own start time over it. Hints are kept apart now and cleared only by a look that started after them.
    [Fact]
    public void A_deploy_hint_during_a_look_brings_another_look_on_the_next_tick()
    {
        using var watch = new Watch();
        var pr619 = new PullRequestLink("AppifySheets", "iam.ge", 619);
        var other = watch.Tasks.Create("Portal: export", Maybe<Guid>.None, watch.Tasks.NewSession("s2", @"C:\repos\iam.ge")).Value;
        Assert.True(watch.Tasks.AddPullRequest(other.Id, pr619).IsSuccess);
        watch.Tasks.Arrived(Build, new Dictionary<string, PullRequestArrival>
        {
            [Portal.Key] = new(PullRequestState.Merged, false),
            [pr619.Key] = new(PullRequestState.Merged, false),
        });
        Assert.True(watch.Tasks.SetDeployRecipe(watch.Id, [Page], Maybe<string>.None).IsSuccess);
        watch.GitHub[Portal.Key] = NotYetThere;
        watch.Pages[Page] = Body;
        // The other task reports its deploy while the look is out: from inside the page's read, which is after the look
        // started and before its answer is heard. The look then ends with "not yet".
        watch.OnRead = _ =>
        {
            watch.OnRead = null;
            Assert.True(watch.Tasks.MarkDeployed(other.Id, "2026.11.29.15-0a1b2c3 in the logs").IsSuccess);
        };

        watch.Start();
        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.Single(watch.Read);
        Assert.True(watch.Task.HasLiveRecipe);

        // The hint still stands: the next tick looks again, well before five minutes.
        watch.Pages[Page] = "2026.11.29.15-0a1b2c3";
        watch.GitHub[Portal.Key] = Holds;
        watch.Clock.AdvanceBy(TimeSpan.FromMinutes(1).Ticks);
        Assert.Equal(2, watch.Read.Count);
        Assert.IsType<DeployRecipeState.Matched>(watch.Task.DeployRecipe.Value.State);

        // A hint answered by a look that started after it is cleared.
        var hints = DeployRecipes.Hinted(ImmutableDictionary<RecipeKey, long>.Empty, watch.Tasks.Board, Guid.NewGuid(), ["appifysheets/iam.ge"], 5);
        Assert.Empty(hints);
        var key = new RecipeKey(Guid.NewGuid(), Now);
        var one = ImmutableDictionary<RecipeKey, long>.Empty.Add(key, 5);
        Assert.Single(DeployRecipes.Cleared(one, key, 4));
        Assert.Empty(DeployRecipes.Cleared(one, key, 6));
    }

    [Fact]
    public void Deskbars_own_repository_is_refused_once_the_running_build_is_known()
    {
        using var watch = new Watch(Ours);
        watch.Tasks.Arrived(Build, new Dictionary<string, PullRequestArrival>());
        Assert.Equal(DeployRecipes.OwnRepositoryRefusal, watch.Tasks.SetDeployRecipe(watch.Id, [Page], Maybe<string>.None).Error);
        Assert.True(watch.Task.DeployRecipe.HasNoValue);
    }

    // --- the pipe ------------------------------------------------------------------------------------------------------

    WorkspaceManagerFor Pipe() => new();

    sealed class WorkspaceManagerFor
    {
        public TaskService Tasks { get; } = new(new MemoryStore(), () => Now);
        readonly Deskbar.Core.WorkspaceManager manager;

        public WorkspaceManagerFor()
        {
            manager = new Deskbar.Core.WorkspaceManager(new FakeDesktops(), new FakeMonitor(), new FakeTitles(), new FakeStore(), ownProcessId: 4242);
            Assert.True(manager.Start().IsSuccess);
        }

        public ControlReply Ran(params string[] args) => new RemoteControl(manager, tasks: Tasks).Execute(args);
    }

    [Fact]
    public void Task_deploy_check_sets_the_recipe_and_task_show_returns_it()
    {
        var pipe = Pipe();
        pipe.Ran("task", "new", "Portal: last seen", "--session", "s1", "--from", @"C:\repos\iam.ge");
        pipe.Ran("task", "pr", Portal.Url, "--session", "s1");

        var reply = pipe.Ran("task", "deploy-check", Page, "--session", "s1");
        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Contains("\"deployRecipe\"", reply.Output);
        Assert.Matches("\"state\":\\s*\"live\"", reply.Output);
        var id = pipe.Tasks.Board.Tasks.Single().Id;
        Assert.Equal([Page], pipe.Tasks.Board.Tasks.Single().DeployRecipe.Value.Urls);

        // By the task's id, replacing the first; and a page where the id belongs is the session's form without --session.
        Assert.Equal(ControlReply.Ok, pipe.Ran("task", "deploy-check", id.ToString()[..8], Page2, "--repo", "AppifySheets/iam.ge").ExitCode);
        Assert.Equal([Page2], pipe.Tasks.Board.Tasks.Single().DeployRecipe.Value.Urls);
        Assert.Contains("needs --session", pipe.Ran("task", "deploy-check", Page).Output);
        Assert.Contains("needs --session", pipe.Ran("task", "deploy-check", $"{Page}\n{Page2}").Output);
        Assert.NotEqual(ControlReply.Ok, pipe.Ran("task", "deploy-check", "app.iam.ge/version", "--session", "s1").ExitCode);

        // The `-` form's stdin arrives as one word with the pages on lines of their own.
        Assert.Equal(ControlReply.Ok, pipe.Ran("task", "deploy-check", $"{Page}?a=1&b=2\n{Page2}\n", "--session", "s1").ExitCode);
        Assert.Equal([$"{Page}?a=1&b=2", Page2], pipe.Tasks.Board.Tasks.Single().DeployRecipe.Value.Urls);

        Assert.Contains(ControlUsage.All, c => c.Verb == "task" && c.Arguments.StartsWith("deploy-check -|<url>...", StringComparison.Ordinal));
        Assert.Contains(ControlUsage.All, c => c.Verb == "task" && c.Arguments.StartsWith("deploy-check <id> -|<url>...", StringComparison.Ordinal));
    }
}
