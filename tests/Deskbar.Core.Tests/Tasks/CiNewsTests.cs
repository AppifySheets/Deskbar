using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// The relay's CI news messages (Deskbar task 4c8b43d7, relay/src/ci.js compact): what is read, and that nothing else is.
public sealed class CiNewsTests
{
    [Fact]
    public void ASummaryIsRead()
    {
        var news = CiNews.Parse("""
            {"news":{"repository":"AppifySheets/Deskbar","kind":"run","id":7,"name":"CI","branch":"feat/x","sha":"abc",
             "conclusion":"failure","url":"https://github.com/AppifySheets/Deskbar/actions/runs/7","pullRequests":[12,13],"at":null}}
            """).Value;

        Assert.Equal("AppifySheets/Deskbar", news.Repository);
        Assert.Equal("failure", news.Conclusion);
        Assert.Equal([12, 13], news.PullRequests);
        Assert.True(news.Red);
    }

    [Fact]
    public void NullFieldsReadAsEmpty()
    {
        var news = CiNews.Parse("""{"news":{"repository":"a/b","kind":"suite","name":null,"branch":null,"conclusion":"success","pullRequests":null}}""").Value;

        Assert.Equal("", news.Branch);
        Assert.Empty(news.PullRequests);
        Assert.False(news.Red);
    }

    [Fact]
    public void OnlyTheGreetingIsAHello()
    {
        Assert.True(CiNews.IsHello("""{"hello":{"owners":["appifysheets"]}}"""));
        Assert.False(CiNews.IsHello("""{"news":{"repository":"a/b","branch":"hello"}}"""));
        Assert.False(CiNews.IsHello("pong"));
    }

    [Theory]
    [InlineData("""{"hello":{"owners":["appifysheets"]}}""")]
    [InlineData("pong")]
    [InlineData("{not json")]
    [InlineData("""{"news":{"kind":"run"}}""")]
    [InlineData("""{"news":"text"}""")]
    public void AnythingElseIsSkipped(string message) => Assert.True(CiNews.Parse(message).HasNoValue);
}
