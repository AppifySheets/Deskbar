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

    // A session belongs to the account that started it (Deskbar task 77bcb706). The key's shape was measured on Claude
    // Code 2.1.347: "login:<accountUuid>:<organizationUuid>>login:<accountUuid>:<organizationUuid>", from, then to.
    static JsonObject Approved(string text) => JsonNode.Parse(text)!["approvedAccountMoves"]!.AsObject();

    static ClaudeAccount Account(string user, string org) =>
        ClaudeAccounts.SignedIn(Credentials(user, org), Config(user, org, $"{user}@example.com")).Value;

    [Fact]
    public void The_move_key_is_the_one_Claude_Code_writes() =>
        Assert.Equal("login:u1:o1>login:u2:o2", ClaudeAccounts.MoveKey(Account("u1", "o1"), Account("u2", "o2")).Value);

    [Fact]
    public void Every_move_between_stored_accounts_is_approved_both_ways_and_nothing_else_changes()
    {
        var text = ClaudeAccounts.WithMovesApproved(Config("u1", "o1", "me@example.com"), [Account("u1", "o1"), Account("u2", "o2")]).Value.Value;

        var approved = Approved(text);
        Assert.Equal(2, approved.Count);
        Assert.True(approved["login:u1:o1>login:u2:o2"]!.GetValue<bool>());
        Assert.True(approved["login:u2:o2>login:u1:o1"]!.GetValue<bool>());
        // The rest of the file is Claude Code's and stays as it was.
        var root = JsonNode.Parse(text)!.AsObject();
        Assert.Equal(12, root["numStartups"]!.GetValue<int>());
        Assert.Equal("ა-b+c", root["userID"]!.GetValue<string>());
        Assert.True(root["projects"]!["C:/repos/X"]!["hasTrustDialogAccepted"]!.GetValue<bool>());
    }

    [Fact]
    public void A_server_approves_the_accounts_Claude_Code_knows_without_any_stored()
    {
        // A paired server never switches through the tray; it is only signed in to another account than the PC that
        // started the task. Claude Code's own knownAccounts names both, as measured on that server.
        var config = """
            {
              "knownAccounts": {
                "u1": { "emailAddress": "me@example.com", "organizations": { "o1": "Mine" } },
                "u2": { "emailAddress": "me@work.example", "organizations": { "o2": "Work", "o3": "Other" } },
                "u3": "not an account", "u4": []
              }
            }
            """;

        var approved = Approved(ClaudeAccounts.WithMovesApproved(config, []).Value.Value);

        // Three logins (u1:o1, u2:o2, u2:o3), each to each other: six moves.
        Assert.Equal(6, approved.Count);
        Assert.NotNull(approved["login:u2:o3>login:u1:o1"]);
        Assert.NotNull(approved["login:u2:o2>login:u2:o3"]);
    }

    [Fact]
    public void Nothing_is_written_when_every_move_is_already_approved_and_entries_are_kept()
    {
        var config = """
            { "approvedAccountMoves": { "login:u1:o1>login:u2:o2": true, "login:u9:o9>login:u1:o1": true } }
            """;
        var accounts = new[] { Account("u1", "o1"), Account("u2", "o2") };

        var once = ClaudeAccounts.WithMovesApproved(config, accounts).Value.Value;
        var approved = Approved(once);

        Assert.Equal(3, approved.Count);
        Assert.NotNull(approved["login:u9:o9>login:u1:o1"]);
        Assert.True(ClaudeAccounts.WithMovesApproved(once, accounts).Value.HasNoValue);
    }

    [Fact]
    public void One_account_or_one_without_an_organization_approves_nothing() =>
        Assert.True(ClaudeAccounts.WithMovesApproved("{}", [Account("u1", "o1"), Account("u2", "")]).Value.HasNoValue);

    [Fact]
    public void A_config_caught_halfway_through_a_write_is_left_alone() =>
        Assert.True(ClaudeAccounts.WithMovesApproved("{\"oauthAccount\": {", [Account("u1", "o1"), Account("u2", "o2")]).IsFailure);

    // A server that never saw the client's account (Deskbar task db1f200c): the client carries its logins on the start.
    const string ClientUser = "11111111-1111-1111-1111-111111111111", ClientOrg = "22222222-2222-2222-2222-222222222222";
    const string ServerUser = "33333333-3333-3333-3333-333333333333", ServerOrg = "44444444-4444-4444-4444-444444444444";

    [Fact]
    public void The_client_sends_its_known_and_stored_logins_once_each_and_nothing_secret()
    {
        var config = $$"""
            { "knownAccounts": { "{{ClientUser}}": { "organizations": { "{{ClientOrg}}": "Mine" } } } }
            """;

        var logins = ClaudeAccounts.Logins(config, [Account(ClientUser, ClientOrg), Account("u2", "o2")]);

        Assert.Equal([$"login:{ClientUser}:{ClientOrg}", "login:u2:o2"], logins);
        Assert.Equal(["login:u2:o2"], ClaudeAccounts.Logins("{\"oauthAccount\": {", [Account("u2", "o2")]));
    }

    // Deskbar task ca4f20b4: the logins a server reported here go on with this PC's starts to other servers, after this
    // PC's own (so the receiver's cap never drops those), malformed ones dropped and each once.
    [Fact]
    public void The_client_carries_a_servers_logins_after_its_own()
    {
        var config = $$"""
            { "knownAccounts": { "{{ClientUser}}": { "organizations": { "{{ClientOrg}}": "Mine" } } } }
            """;

        var logins = ClaudeAccounts.Logins(config, [],
            [$"login:{ServerUser}:{ServerOrg}", $"login:{ClientUser}:{ClientOrg}", "login:u9:o9"]);

        Assert.Equal([$"login:{ClientUser}:{ClientOrg}", $"login:{ServerUser}:{ServerOrg}"], logins);
    }

    [Fact]
    public void The_server_approves_the_move_from_an_account_it_never_saw_to_its_own()
    {
        var config = $$"""
            { "knownAccounts": { "{{ServerUser}}": { "organizations": { "{{ServerOrg}}": "Work" } } } }
            """;

        var approved = Approved(ClaudeAccounts.WithMovesApproved(config, [], [$"login:{ClientUser}:{ClientOrg}"]).Value.Value);

        Assert.Equal(2, approved.Count);
        Assert.True(approved[$"login:{ClientUser}:{ClientOrg}>login:{ServerUser}:{ServerOrg}"]!.GetValue<bool>());
        Assert.NotNull(approved[$"login:{ServerUser}:{ServerOrg}>login:{ClientUser}:{ClientOrg}"]);
    }

    [Fact]
    public void Carried_logins_not_shaped_as_Claude_Code_writes_them_are_dropped_and_capped()
    {
        var bad = new[] { "login:u1:o1", "login:x", $"login:{ClientUser}:{ClientOrg}>login:{ServerUser}:{ServerOrg}", $"logout:{ClientUser}:{ClientOrg}" };
        var good = Enumerable.Range(0, ClaudeAccounts.CarriedLimit + 5).Select(_ => $"login:{Guid.NewGuid()}:{ClientOrg}").ToList();

        var carried = ClaudeAccounts.CarriedLogins(bad.Concat(good));

        Assert.Equal(good.Take(ClaudeAccounts.CarriedLimit), carried);
    }

    [Fact]
    public void The_signed_in_account_counts_even_when_knownAccounts_does_not_list_it()
    {
        // A fresh /login on a server, not in knownAccounts yet: the carried login must still move to it.
        var config = Config(ServerUser, ServerOrg, "me@work.example");

        var approved = Approved(ClaudeAccounts.WithMovesApproved(config, [], [$"login:{ClientUser}:{ClientOrg}"]).Value.Value);

        Assert.True(approved[$"login:{ClientUser}:{ClientOrg}>login:{ServerUser}:{ServerOrg}"]!.GetValue<bool>());
    }
}
