using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Remote;

// Whether another machine can restore a repository's packages (Deskbar-reports #173, BuildNeeds): the names its NuGet.Config
// reads credentials from, and the verdict against the names a server says it has.
public sealed class BuildNeedsTests : IDisposable
{
    readonly string temp = Directory.CreateTempSubdirectory("deskbar-build-needs").FullName;

    public void Dispose() => Directory.Delete(temp, recursive: true);

    const string PrivateFeed = """
        <configuration>
          <packageSources><add key="github" value="https://nuget.pkg.github.com/%OWNER%/index.json" /></packageSources>
          <packageSourceCredentials>
            <github>
              <add key="Username" value="%FEED_USER%" />
              <add key="ClearTextPassword" value="%FEED_TOKEN%" />
            </github>
          </packageSourceCredentials>
        </configuration>
        """;

    sealed class ListingGit(string top, Result<string> files) : IGit
    {
        public Task<Result<string>> Run(string repoOrWorktree, params string[] arguments) =>
            Task.FromResult(arguments[0] == "rev-parse" ? Result.Success(top + "\n") : files);

        public Task<Result<string>> Run(string repoOrWorktree, TimeSpan timeout, params string[] arguments) => Run(repoOrWorktree, arguments);
    }

    static Maybe<IReadOnlyList<string>> Has(params string[] names) => Maybe.From<IReadOnlyList<string>>(names);

    [Fact]
    public void Only_the_credentials_placeholders_count()
    {
        Assert.Equal(["FEED_USER", "FEED_TOKEN"], BuildNeeds.NamesIn(PrivateFeed));
        Assert.Empty(BuildNeeds.NamesIn("<configuration><packageSources /></configuration>"));
        Assert.Empty(BuildNeeds.NamesIn("not xml"));
    }

    [Fact]
    public async Task A_config_below_the_top_folder_is_read_and_a_missing_one_needs_nothing()
    {
        Directory.CreateDirectory(Path.Combine(temp, "src"));
        File.WriteAllText(Path.Combine(temp, "src", "NuGet.Config"), PrivateFeed);

        Assert.Equal(["FEED_USER", "FEED_TOKEN"], await BuildNeeds.Of(new ListingGit(temp, "src/NuGet.Config\0gone/nuget.config\0"), temp));
        Assert.Empty(await BuildNeeds.Of(new ListingGit(temp, ""), temp));
        Assert.Empty(await BuildNeeds.Of(new ListingGit(temp, Result.Failure<string>("fatal: not a git repository")), temp));
    }

    [Fact]
    public void A_server_without_the_variables_cannot_build_it()
    {
        var why = BuildNeeds.WhyNot(["FEED_USER", "FEED_TOKEN"], Has("PATH", "feed_user"), "IT-PC094");

        Assert.Equal("IT-PC094 cannot restore its repository's packages: it has no FEED_TOKEN.", why.Value);
    }

    [Fact]
    public void A_server_with_them_can_and_a_repository_without_needs_goes_anywhere()
    {
        Assert.True(BuildNeeds.WhyNot(["FEED_USER"], Has("PATH", "feed_user"), "IT-PC094").HasNoValue);
        Assert.True(BuildNeeds.WhyNot([], Maybe<IReadOnlyList<string>>.None, "IT-PC094").HasNoValue);
    }

    // An older server lists no names: an automatic move does not guess.
    [Fact]
    public void A_server_that_does_not_say_is_not_guessed_at() =>
        Assert.Contains("does not say", BuildNeeds.WhyNot(["FEED_USER"], Maybe<IReadOnlyList<string>>.None, "OLD-PC").Value);

    [Fact]
    public void The_names_come_without_values() =>
        Assert.Contains("PATH", BuildNeeds.NamesHere(), StringComparer.OrdinalIgnoreCase);
}
