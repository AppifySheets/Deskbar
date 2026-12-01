using Deskbar.Core.Browsers;

namespace Deskbar.Core.Tests.Browsers;

// The keys a browser window's address bar text is looked up under in the browser's favicon store: the page as shown
// (Edge's bar text matched the store exactly in every case measured), its canonical spelling, and the site's origin for
// a page whose own icon is not filed yet. Anything that is not a web page has no keys, and the browser's icon stands.
public sealed class TabAddressTests
{
    [Fact]
    public void A_full_url_is_looked_up_as_shown_with_its_fragment_and_query()
    {
        var address = TabAddress.Parse("https://100.65.0.11:9443/#!/3/docker/stacks/apps?id=12&type=2").Value;

        Assert.Equal("https://100.65.0.11:9443/#!/3/docker/stacks/apps?id=12&type=2", address.Pages[0]);
        Assert.Equal(["https://100.65.0.11:9443/"], address.Origins);
    }

    [Fact]
    public void A_bare_origin_is_also_tried_with_the_trailing_slash_chromium_files_it_under()
    {
        var address = TabAddress.Parse("https://github.com").Value;

        Assert.Equal(["https://github.com", "https://github.com/"], address.Pages);
        Assert.Equal(["https://github.com/"], address.Origins);
    }

    [Fact]
    public void Chromes_shortened_form_is_tried_as_https_then_http_with_and_without_www()
    {
        var address = TabAddress.Parse("github.com/AppifySheets/Deskbar").Value;

        Assert.Equal([
            "https://github.com/AppifySheets/Deskbar", "https://www.github.com/AppifySheets/Deskbar",
            "http://github.com/AppifySheets/Deskbar", "http://www.github.com/AppifySheets/Deskbar"], address.Pages);
        Assert.Equal(["https://github.com/", "https://www.github.com/", "http://github.com/", "http://www.github.com/"], address.Origins);
    }

    [Fact]
    public void A_shortened_address_that_already_has_www_is_not_given_a_second()
    {
        var address = TabAddress.Parse("www.example.com").Value;

        Assert.Equal(["https://www.example.com/", "http://www.example.com/"], address.Origins);
    }

    [Fact]
    public void A_host_with_a_port_and_no_scheme_is_still_a_web_address()
    {
        var address = TabAddress.Parse("localhost:5173/app").Value;

        Assert.Equal(["https://localhost:5173/", "https://www.localhost:5173/", "http://localhost:5173/", "http://www.localhost:5173/"], address.Origins);
    }

    [Fact]
    public void A_non_ascii_path_and_host_are_also_tried_in_their_escaped_form()
    {
        var address = TabAddress.Parse("https://ტესტი.ge/გვერდი").Value;

        Assert.Contains("https://xn--podi0acc.ge/%E1%83%92%E1%83%95%E1%83%94%E1%83%A0%E1%83%93%E1%83%98", address.Pages);
        Assert.Equal(["https://xn--podi0acc.ge/"], address.Origins);
    }

    [Fact]
    public void An_ipv6_host_keeps_its_brackets_in_the_origin()
    {
        var address = TabAddress.Parse("http://[::1]:8080/x").Value;

        Assert.Equal(["http://[::1]:8080/"], address.Origins);
    }

    [Theory]
    [InlineData("edge://newtab/")]
    [InlineData("chrome://settings")]
    [InlineData("file:///C:/Users/x/report.pdf")]
    [InlineData("about:blank")]
    [InlineData("mailto:someone@example.com")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("how to rename a workspace")]
    [InlineData(null)]
    public void Anything_that_is_not_a_web_page_has_no_favicon_to_look_up(string? text) =>
        Assert.True(TabAddress.Parse(text).HasNoValue);

    [Fact]
    public void An_origins_pages_sort_between_it_and_its_upper_bound()
    {
        var past = TabAddress.PastOrigin("https://github.com/");

        Assert.Equal("https://github.com0", past);
        Assert.True(string.CompareOrdinal("https://github.com/AppifySheets", past) < 0);
        Assert.True(string.CompareOrdinal("https://github.com.evil.io/", past) < 0); // shares the prefix but not the slash
        Assert.True(string.CompareOrdinal("https://github.com.evil.io/", "https://github.com/") < 0); // so it sorts before the origin
    }
}
