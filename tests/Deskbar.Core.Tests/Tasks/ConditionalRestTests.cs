using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// The pull request look asks GitHub with the last answer's ETag, and a 304 keeps the remembered output (Deskbar task
// 80ee03b4; ConditionalRest holds the reasons). The texts below are what gh 2.x printed on 2026-12-11 for
// `gh api --include repos/o/r/pulls/n --jq ...`, cut to a few headers, as ClaudeCli hands them over: stdout trimmed on a
// success, "<program> exited with code 1." plus stdout and stderr on a failure.
public sealed class ConditionalRestTests
{
    const string Path = "repos/AppifySheets/personalized-health/pulls/655";
    const string Jq = ".state";
    const string ETag = "\"7bc9d17549d4d6161888ca58af99f3f7cb162764cbd266b8a26fb2ec9707a876\"";

    // A 200 as gh prints it: the status line ends in LF, the headers and the blank line after them in CRLF.
    const string Ok =
        "HTTP/2.0 200 OK\n"
        + "Cache-Control: private, max-age=60, s-maxage=60\r\n"
        + "Etag: " + ETag + "\r\n"
        + "X-Ratelimit-Used: 2336\r\n"
        + "\r\n"
        + "{\"state\":\"OPEN\"}";

    // A 304 with --jq: gh exits 1, the status line and headers on stdout, jq's complaint on stderr.
    const string NotModified =
        "C:\\Program Files\\GitHub CLI\\gh.exe exited with code 1.\n"
        + "HTTP/2.0 304 Not Modified\n"
        + "Etag: " + ETag + "\r\n"
        + "X-Ratelimit-Used: 2337\r\n"
        + "unexpected end of JSON input";

    static readonly RestAnswer Remembered = new(ETag, "{\"state\":\"OPEN\"}");

    [Fact]
    public void The_first_look_asks_without_an_etag() =>
        Assert.Equal(["api", "--include", Path, "--jq", Jq], ConditionalRest.Arguments(Path, Jq, Maybe<RestAnswer>.None));

    [Fact]
    public void A_later_look_sends_the_last_etag() =>
        Assert.Equal(["api", "--include", "-H", $"If-None-Match: {ETag}", Path, "--jq", Jq],
            ConditionalRest.Arguments(Path, Jq, Remembered));

    [Fact]
    public void A_200_gives_the_output_after_the_headers_and_remembers_its_etag()
    {
        var read = ConditionalRest.Read(Result.Success(Ok), Maybe<RestAnswer>.None);

        Assert.True(read.IsSuccess);
        Assert.Equal("{\"state\":\"OPEN\"}", read.Value.Output);
        Assert.Equal(Remembered, read.Value.Remember.Value);
    }

    [Fact]
    public void A_200_replaces_what_was_remembered()
    {
        var merged = Ok.Replace("{\"state\":\"OPEN\"}", "{\"state\":\"MERGED\"}").Replace(ETag, "\"new\"");

        var read = ConditionalRest.Read(Result.Success(merged), Remembered);

        Assert.Equal("{\"state\":\"MERGED\"}", read.Value.Output);
        Assert.Equal(new RestAnswer("\"new\"", "{\"state\":\"MERGED\"}"), read.Value.Remember.Value);
    }

    // A repository with no workflow runs: the --jq prints nothing, and the blank line after the headers is trimmed away.
    [Fact]
    public void A_200_with_no_output_is_an_empty_answer()
    {
        var read = ConditionalRest.Read(Result.Success($"HTTP/2.0 200 OK\nDate: now\nEtag: {ETag}"), Maybe<RestAnswer>.None);

        Assert.Equal("", read.Value.Output);
        Assert.Equal(ETag, read.Value.Remember.Value.ETag);
    }

    [Fact]
    public void A_weak_etag_is_kept_as_it_came()
    {
        var read = ConditionalRest.Read(Result.Success(Ok.Replace("Etag: " + ETag, "ETag: W/\"abc\"")), Maybe<RestAnswer>.None);

        Assert.Equal("W/\"abc\"", read.Value.Remember.Value.ETag);
    }

    [Fact]
    public void A_200_without_an_etag_is_read_and_nothing_is_remembered()
    {
        var read = ConditionalRest.Read(Result.Success(Ok.Replace("Etag: " + ETag + "\r\n", "")), Remembered);

        Assert.Equal("{\"state\":\"OPEN\"}", read.Value.Output);
        Assert.True(read.Value.Remember.HasNoValue);
    }

    [Fact]
    public void A_304_keeps_the_remembered_output()
    {
        var read = ConditionalRest.Read(Result.Failure<string>(NotModified), Remembered);

        Assert.True(read.IsSuccess);
        Assert.Equal(Remembered.Output, read.Value.Output);
        Assert.Equal(Remembered, read.Value.Remember.Value);
    }

    [Fact]
    public void A_304_with_nothing_remembered_is_a_failure() =>
        Assert.True(ConditionalRest.Read(Result.Failure<string>(NotModified), Maybe<RestAnswer>.None).IsFailure);

    [Fact]
    public void Another_failure_stays_a_failure_even_with_an_answer_remembered()
    {
        const string refused = "gh.exe exited with code 1.\nHTTP/2.0 403 Forbidden\ngh: API rate limit exceeded (HTTP 403)";

        var read = ConditionalRest.Read(Result.Failure<string>(refused), Remembered);

        Assert.True(read.IsFailure);
        Assert.Equal(refused, read.Error);
    }

    [Fact]
    public void Output_without_headers_is_a_failure() =>
        Assert.True(ConditionalRest.Read(Result.Success("{\"state\":\"OPEN\"}"), Maybe<RestAnswer>.None).IsFailure);

    [Fact]
    public void A_200_whose_jq_failed_is_not_taken_for_a_304()
    {
        const string jqFailed = "gh.exe exited with code 1.\nHTTP/2.0 200 OK\nEtag: \"x\"\r\n\r\nfailed to parse jq expression";

        Assert.True(ConditionalRest.Read(Result.Failure<string>(jqFailed), Remembered).IsFailure);
    }

    [Fact]
    public void A_failure_loses_the_response_headers_but_keeps_the_status_and_the_messages()
    {
        const string refused =
            "gh.exe exited with code 1.\n"
            + "HTTP/2.0 403 Forbidden\n"
            + "Date: Fri, 11 Dec 2026 07:02:12 GMT\r\n"
            + "X-Ratelimit-Remaining: 0\r\n"
            + "\r\n"
            + "{\"message\":\"API rate limit exceeded\"}\n"
            + "gh: API rate limit exceeded (HTTP 403)";

        var read = ConditionalRest.Read(Result.Failure<string>(refused), Remembered);

        Assert.Equal(
            "gh.exe exited with code 1.\nHTTP/2.0 403 Forbidden\n{\"message\":\"API rate limit exceeded\"}\ngh: API rate limit exceeded (HTTP 403)",
            read.Error);
    }
}
