using System.Text.Json.Nodes;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// Switching Claude subscriptions (Deskbar task 6ff7038b). The two files are Claude Code's, so as with ClaudeTrustTests what
// matters most is what is NOT changed: the MCP sign-ins beside the account's, and everything else in .claude.json.
public class ClaudeAccountsTests
{
    // The shapes measured on Claude Code 2.1.346, with made-up values.
    static string Credentials(string user, string org, string token = "rt-1") => $$$"""
        {"mcpOAuth":{"context7|1":{"accessToken":"mcp"}},"claudeAiOauth":{"accessToken":"at","refreshToken":"{{{token}}}","expiresAt":1797251311964,"refreshTokenExpiresAt":1799000000000,"subscriptionType":"max","accountUuid":"{{{user}}}","organizationUuid":"{{{org}}}"}}
        """;

    static string Config(string user, string org, string email, string orgName = "Acme") => $$"""
        {
          "numStartups": 12,
          "projects": { "C:/repos/X": { "hasTrustDialogAccepted": true } },
          "oauthAccount": { "accountUuid": "{{user}}", "organizationUuid": "{{org}}", "emailAddress": "{{email}}", "organizationName": "{{orgName}}" },
          "userID": "ა-b+c"
        }
        """;

    [Fact]
    public void The_signed_in_account_is_read_from_both_files()
    {
        var account = ClaudeAccounts.SignedIn(Credentials("u1", "o1"), Config("u1", "o1", "me@example.com")).Value;

        Assert.Equal("u1/o1", account.Key);
        Assert.Equal("me@example.com", account.Email);
        Assert.Equal("me@example.com (Acme, max)", ClaudeAccounts.Label(account));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1799000000000), account.SignInUntil);
        // The sign-in alone is kept, not the MCP servers' sign-ins beside it.
        Assert.DoesNotContain("mcpOAuth", account.Credentials);
    }

    [Fact]
    public void A_sign_in_halfway_done_is_not_an_account() =>
        Assert.True(ClaudeAccounts.SignedIn(Credentials("u2", "o1"), Config("u1", "o1", "me@example.com")).IsFailure);

    [Fact]
    public void Logged_out_is_not_an_account()
    {
        Assert.True(ClaudeAccounts.SignedIn("""{"mcpOAuth":{}}""", Config("u1", "o1", "me@example.com")).IsFailure);
        Assert.True(ClaudeAccounts.SignedIn(null, null).IsFailure);
    }

    // The usage meter's account key (Deskbar task c8971750): the credentials alone when they name the account, so the
    // large .claude.json is never read; a token rotation keeps the key, another account or organization changes it.
    [Fact]
    public void The_account_key_comes_from_the_credentials_alone_when_they_name_it()
    {
        var configRead = false;
        string? Config_() { configRead = true; return null; }

        Assert.Equal("u1/o1", ClaudeAccounts.KeyOf(Credentials("u1", "o1"), Config_).Value);
        Assert.Equal("u1/o1", ClaudeAccounts.KeyOf(Credentials("u1", "o1", "rt-rotated"), Config_).Value);
        Assert.Equal("u1/o2", ClaudeAccounts.KeyOf(Credentials("u1", "o2"), Config_).Value);
        Assert.False(configRead);
    }

    [Fact]
    public void An_older_credentials_file_takes_the_key_from_the_profile()
    {
        const string old = """{"claudeAiOauth":{"accessToken":"at","refreshToken":"rt"}}""";

        Assert.Equal("u1/o1", ClaudeAccounts.KeyOf(old, () => Config("u1", "o1", "me@example.com")).Value);
    }

    [Fact]
    public void Logged_out_has_no_account_key() =>
        Assert.True(ClaudeAccounts.KeyOf("""{"mcpOAuth":{}}""", () => null).HasNoValue);

    [Fact]
    public void Switching_replaces_the_sign_in_and_keeps_the_MCP_sign_ins()
    {
        var other = ClaudeAccounts.SignedIn(Credentials("u2", "o2", "rt-2"), Config("u2", "o2", "work@example.com")).Value;

        var after = JsonNode.Parse(ClaudeAccounts.WithCredentials(Credentials("u1", "o1"), other).Value)!.AsObject();

        Assert.Equal("rt-2", after["claudeAiOauth"]!["refreshToken"]!.GetValue<string>());
        Assert.Equal("u2", after["claudeAiOauth"]!["accountUuid"]!.GetValue<string>());
        Assert.Equal("mcp", after["mcpOAuth"]!["context7|1"]!["accessToken"]!.GetValue<string>());
    }

    [Fact]
    public void Switching_replaces_the_profile_and_leaves_the_rest_of_claude_json_alone()
    {
        var other = ClaudeAccounts.SignedIn(Credentials("u2", "o2"), Config("u2", "o2", "work@example.com", "Work")).Value;

        var text = ClaudeAccounts.WithProfile(Config("u1", "o1", "me@example.com"), other).Value;
        var after = JsonNode.Parse(text)!.AsObject();

        Assert.Equal("work@example.com", after["oauthAccount"]!["emailAddress"]!.GetValue<string>());
        Assert.Equal(12, after["numStartups"]!.GetValue<int>());
        Assert.True(after["projects"]!["C:/repos/X"]!["hasTrustDialogAccepted"]!.GetValue<bool>());
        // Written as Claude Code writes it: text as it is, "\n" line ends.
        Assert.Contains("ა-b+c", text);
        Assert.DoesNotContain("\r\n", text);
    }

    [Fact]
    public void A_claude_json_caught_halfway_through_a_write_is_never_overwritten()
    {
        var account = ClaudeAccounts.SignedIn(Credentials("u1", "o1"), Config("u1", "o1", "me@example.com")).Value;

        Assert.True(ClaudeAccounts.WithProfile("""{ "numStartups": 1, "proj""", account).IsFailure);
    }

    [Fact]
    public void A_stored_account_reads_back_whole()
    {
        var account = ClaudeAccounts.SignedIn(Credentials("u1", "o1"), Config("u1", "o1", "me@example.com")).Value;

        Assert.Equal(account, ClaudeAccounts.Deserialize(ClaudeAccounts.Serialize(account)).Value);
        Assert.True(ClaudeAccounts.Deserialize("not json").HasNoValue);
    }

    [Fact]
    public void An_account_is_found_by_number_key_or_unique_email()
    {
        var personal = ClaudeAccounts.SignedIn(Credentials("u1", "o1"), Config("u1", "o1", "me@example.com", "Personal")).Value;
        var team = ClaudeAccounts.SignedIn(Credentials("u1", "o2"), Config("u1", "o2", "me@example.com", "Team")).Value;
        var work = ClaudeAccounts.SignedIn(Credentials("u2", "o3"), Config("u2", "o3", "work@example.com")).Value;
        var stored = ClaudeAccounts.Ordered([work, team, personal]);

        Assert.Equal([personal, team, work], stored);
        Assert.Equal(team, ClaudeAccounts.Find(stored, "2").Value);
        Assert.Equal(team, ClaudeAccounts.Find(stored, "U1/O2").Value);
        Assert.Equal(work, ClaudeAccounts.Find(stored, "Work@Example.com").Value);
        // One email in two organizations is ambiguous: the number says which.
        Assert.True(ClaudeAccounts.Find(stored, "me@example.com").IsFailure);
        Assert.True(ClaudeAccounts.Find(stored, "4").IsFailure);
        Assert.True(ClaudeAccounts.Find(stored, "nobody@example.com").IsFailure);
    }

    [Fact]
    public void The_pipe_never_shows_a_token()
    {
        var account = ClaudeAccounts.SignedIn(Credentials("u1", "o1", "secret-rt"), Config("u1", "o1", "me@example.com")).Value;

        var shown = System.Text.Json.JsonSerializer.Serialize(ClaudeAccounts.Describe(account, 1, current: true));

        Assert.DoesNotContain("secret-rt", shown);
        Assert.DoesNotContain("accessToken", shown);
    }
}
