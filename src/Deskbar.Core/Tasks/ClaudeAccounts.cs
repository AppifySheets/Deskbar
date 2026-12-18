using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// SWITCHING CLAUDE SUBSCRIPTIONS, THE PURE HALF (Deskbar task 6ff7038b). Petre: "give me a simple way to switch between my
// claude subscriptions. what /login would do but with users stored".
//
// What /login leaves behind, measured 2026-12-14 on Claude Code 2.1.346 (Windows):
//   * ~/.claude/.credentials.json, under "claudeAiOauth": accessToken, refreshToken, expiresAt, refreshTokenExpiresAt,
//     scopes, subscriptionType, rateLimitTier, accountUuid, organizationUuid. This is what Claude Code signs its requests
//     with. The same file holds other keys ("mcpOAuth": MCP servers' sign-ins), which belong to no one account and stay.
//   * ~/.claude.json, under "oauthAccount": the profile /status shows (emailAddress, organizationName, planDisplayName,
//     accountUuid, organizationUuid and more). Everything else in that file (projects, trust, tips) stays as it is.
// Both live in %CLAUDE_CONFIG_DIR% instead when that is set; the disk half (ClaudeAccountSwitch in the app) finds them.
//
// So an account is those two objects, kept whole and opaque: nothing here reads a token, refreshes one or talks to
// Anthropic. Switching writes a stored pair back in place of the signed-in pair, which is exactly the state a /login into
// that account would have left, without the browser round trip.
//
// AN ACCOUNT IS A USER IN AN ORGANIZATION. One email can sign in to a personal Max plan and to a Team organization, and
// each is its own sign-in with its own limits, so the key is accountUuid/organizationUuid, never the email alone.
//
// A HALF-WRITTEN SIGN-IN IS NOT AN ACCOUNT. While /login runs, one file can already name the new account and the other
// still the old one; the credentials carry the account's uuid too, so a pair whose two uuids differ is refused rather
// than stored under the wrong name.
public static class ClaudeAccounts
{
    /// <summary>The signed-in account read from the text of .credentials.json and of .claude.json.</summary>
    public static Result<ClaudeAccount> SignedIn(string? credentialsJson, string? configJson)
    {
        var credentials = ClaudeTrust.Parse(credentialsJson).Map(root => root["claudeAiOauth"] as JsonObject);
        var profile = ClaudeTrust.Parse(configJson).Map(root => root["oauthAccount"] as JsonObject);
        if (credentials.GetValueOrDefault() is not { } oauth || Text(oauth, "refreshToken") is null)
            return Result.Failure<ClaudeAccount>("Claude Code is not signed in to a Claude subscription here.");
        if (profile.GetValueOrDefault() is not { } account || Text(account, "accountUuid") is not { } user)
            return Result.Failure<ClaudeAccount>("Claude Code's profile (oauthAccount in .claude.json) is missing.");
        // The credentials name their account since some 2.1 release; an older file does not, and then only the profile says.
        if (Text(oauth, "accountUuid") is { } signed && signed != user)
            return Result.Failure<ClaudeAccount>("Claude Code is halfway through a sign-in (its two files name different accounts).");
        var organization = Text(account, "organizationUuid") ?? Text(oauth, "organizationUuid") ?? "";
        return new ClaudeAccount(
            Key: $"{user}/{organization}",
            Email: Text(account, "emailAddress") ?? user,
            Organization: Text(account, "organizationName") ?? "",
            Plan: Text(oauth, "subscriptionType") ?? Text(account, "planDisplayName") ?? "",
            SignInUntil: Milliseconds(oauth, "refreshTokenExpiresAt"),
            Credentials: oauth.ToJsonString(),
            Profile: account.ToJsonString());
    }

    /// <summary>
    /// The text of .credentials.json with <paramref name="account"/>'s sign-in in place of whatever was there, every
    /// other key (MCP servers' sign-ins) as it was. A missing or empty file becomes one holding only the sign-in.
    /// </summary>
    public static Result<string> WithCredentials(string? credentialsJson, ClaudeAccount account) =>
        Put(credentialsJson, "claudeAiOauth", account.Credentials, ".credentials.json", Compact);

    /// <summary>
    /// Which account Claude Code is signed in to, as the usage meter tells one account from the next (Deskbar task
    /// c8971750, ClaudeSessions.Account.cs): accountUuid/organizationUuid from .credentials.json alone when it names them,
    /// so the large .claude.json is not read at all; from <see cref="SignedIn"/>'s key otherwise (a Claude Code older
    /// than the uuids in its credentials), which reads the profile through <paramref name="configJson"/>. None while not
    /// signed in to a subscription, or halfway through a sign-in. Only compared with itself, never shown or stored.
    /// </summary>
    public static Maybe<string> KeyOf(string? credentialsJson, Func<string?> configJson) =>
        ClaudeTrust.Parse(credentialsJson).Map(root => root["claudeAiOauth"] as JsonObject).GetValueOrDefault() is { } oauth
        && Text(oauth, "refreshToken") is not null && Text(oauth, "accountUuid") is { } user
            ? $"{user}/{Text(oauth, "organizationUuid") ?? ""}"
            : SignedIn(credentialsJson, configJson()).Map(account => account.Key).AsMaybe();

    /// <summary>
    /// The text of .claude.json with <paramref name="account"/>'s profile as "oauthAccount", everything else as it was.
    /// Text that is not a JSON object (a session halfway through its own write) is a failure, never overwritten.
    /// </summary>
    public static Result<string> WithProfile(string? configJson, ClaudeAccount account) =>
        Put(configJson, "oauthAccount", account.Profile, ".claude.json", ClaudeTrust.Written);

    // A SESSION BELONGS TO THE ACCOUNT THAT STARTED IT (Deskbar task 77bcb706, measured 2026-12-15 on Claude Code 2.1.347).
    // After a switch, or on a server signed in to another account than the PC that started the task, a session stops at its
    // next turn on "This session belongs to another account" (Exit / Change login / Copy to … / Continue, and don't ask
    // again for A → B). A background session has no screen for it: it sends nothing and answers only "This session belongs
    // to another account, so nothing was sent", so keep-warm, comments and wake-ups reach nobody and the task stalls.
    //
    // The last choice is remembered in .claude.json as
    //   "approvedAccountMoves": { "login:<accountUuid>:<organizationUuid>>login:<accountUuid>:<organizationUuid>": true }
    // (from, then ">", then to), measured by answering the picker on a server. Petre chose (on the task) to have Deskbar
    // pre-approve every move between his stored accounts, so a switch never stalls a session. The trade-off he accepted: a
    // session that carries on as another account sends its conversation to that account's organization.
    //
    // WHICH ACCOUNTS. Every account in .claude.json's "knownAccounts" (Claude Code's own list of the sign-ins it has seen on
    // this machine: { "<accountUuid>": { "organizations": { "<organizationUuid>": "<name>" } } }, measured on the same
    // server) and every account Deskbar stored (ClaudeAccountSwitch), each to each, both directions. knownAccounts is what
    // covers a paired server: nothing switches there through the tray, it is simply signed in to another account than
    // the PC that started the task, and sessions moved to it stopped on the picker.
    //
    // An account with no organization uuid gets no entry: what Claude Code writes for one was not measured, and a guessed
    // key would only be dead text in his config.

    /// <summary>
    /// The key Claude Code remembers "Continue, and don't ask again" under, for a session started as
    /// <paramref name="from"/> continuing as <paramref name="to"/>; none for an account with no organization uuid.
    /// </summary>
    public static Maybe<string> MoveKey(ClaudeAccount from, ClaudeAccount to) =>
        Login(from).Bind(start => Login(to).Map(now => $"{start}>{now}"));

    /// <summary>
    /// The text of .claude.json with every move between two different accounts approved, the accounts being those in its
    /// "knownAccounts" and <paramref name="accounts"/> (the stored ones), entries
    /// already there (other accounts, or ones Claude Code wrote) kept. None when nothing is missing, so the caller writes
    /// nothing: every running session rewrites that file, and a write that changes nothing only races them for no gain.
    /// Text that is not a JSON object is a failure, never overwritten.
    /// </summary>
    public static Result<Maybe<string>> WithMovesApproved(string? configJson, IReadOnlyCollection<ClaudeAccount> accounts,
        IEnumerable<string>? carried = null) =>
        ClaudeTrust.Parse(configJson).ToResult(".claude.json is not a JSON object Deskbar can read, so it was left as it is.")
            .Map(root =>
            {
                var approved = root["approvedAccountMoves"] as JsonObject ?? new JsonObject();
                var logins = Known(root)
                    .Concat(accounts.Select(Login).Where(login => login.HasValue).Select(login => login.Value))
                    // The logins a client sent with a hosted start (Deskbar task db1f200c, see CarriedLogins): only those
                    // shaped as Claude Code writes them, and only so many, since they come off the link.
                    .Concat(CarriedLogins(carried ?? []))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                var missing = logins
                    .SelectMany(from => logins.Where(to => to != from).Select(to => $"{from}>{to}"))
                    .Where(key => approved[key] is null)
                    .ToList();
                if (missing.Count == 0) return Maybe<string>.None;
                missing.ForEach(key => approved[key] = true);
                // Attached only now: a new object is set into the root once, an existing one is already in it.
                if (root["approvedAccountMoves"] is not JsonObject) root["approvedAccountMoves"] = approved;
                return Maybe.From(root.ToJsonString(ClaudeTrust.Written));
            });

    // A SERVER THAT NEVER SAW THE ACCOUNT (Deskbar task db1f200c). A session moved to a paired server, or started there,
    // belongs to the account the CLIENT runs as. When the server has never signed in to that account, its knownAccounts
    // lacks it and the approvals above leave out the one move that matters (client's account > server's account), so the
    // session still stopped on the picker. So the client sends its logins (Logins: its knownAccounts and stored accounts,
    // account and organization uuids only, never a token) with every hosted start (StartHosted.Logins), and the server
    // approves the moves between them and its own before the session runs (RemoteHosting.Run).

    /// <summary>How many carried logins a server takes from one start; more are dropped (each to each is a square).</summary>
    public const int CarriedLimit = 32;

    /// <summary>
    /// Every login this machine knows, as "login:&lt;accountUuid&gt;:&lt;organizationUuid&gt;": those in .claude.json's
    /// "knownAccounts" and those of <paramref name="accounts"/> (the stored ones), each once. Uuids only, nothing secret,
    /// so they may go to a paired server. A config that does not parse gives only the stored ones. Then
    /// <paramref name="carried"/>, the logins other machines sent here (Deskbar task ca4f20b4): a session started on one
    /// server and moved on to another belongs to the first one's account, which only this PC has heard of. This machine's
    /// own come first, so the receiver's <see cref="CarriedLimit"/> never drops them for another machine's.
    /// </summary>
    public static IReadOnlyList<string> Logins(string? configJson, IReadOnlyCollection<ClaudeAccount> accounts,
        IEnumerable<string>? carried = null) =>
        ClaudeTrust.Parse(configJson).Map(Known).GetValueOrDefault([])
            .Concat(accounts.Select(Login).Where(login => login.HasValue).Select(login => login.Value))
            .Concat(CarriedLogins(carried ?? []))
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// The logins from another machine a server may approve: "login:&lt;uuid&gt;:&lt;uuid&gt;" with both parts real uuids
    /// (what Claude Code writes; anything else would only be dead text in .claude.json), the first <see cref="CarriedLimit"/>.
    /// </summary>
    public static IReadOnlyList<string> CarriedLogins(IEnumerable<string> logins) =>
        logins
            // A null element can come off the link from a buggy peer (the serializer does not check list elements); it
            // is skipped, never a NullReferenceException that would lose the whole set (review of Deskbar task ca4f20b4).
            .Where(login => login is not null && login.Split(':') is ["login", var user, var organization]
                            && Guid.TryParse(user, out _) && Guid.TryParse(organization, out _))
            .Distinct(StringComparer.Ordinal)
            .Take(CarriedLimit)
            .ToList();

    // Every "login:<accountUuid>:<organizationUuid>" in knownAccounts, and the signed-in one in "oauthAccount" (review of
    // Deskbar task db1f200c: an older Claude Code, or a fresh /login, may not list it in knownAccounts yet, and on a server
    // it is the very account a carried login must move to); anything not shaped as measured is skipped.
    static IEnumerable<string> Known(JsonObject root) =>
        SignedInLogin(root).Concat(KnownAccounts(root));

    static IEnumerable<string> SignedInLogin(JsonObject root) =>
        root["oauthAccount"] is JsonObject profile && Text(profile, "accountUuid") is { Length: > 0 } user
            && Text(profile, "organizationUuid") is { Length: > 0 } organization
            ? [$"login:{user}:{organization}"]
            : [];

    static IEnumerable<string> KnownAccounts(JsonObject root) =>
        root["knownAccounts"] is JsonObject known
            ? known
                // A value that is not an object is skipped: its string indexer would throw, not answer null.
                .Where(account => account.Key.Length > 0 && account.Value is JsonObject entry && entry["organizations"] is JsonObject)
                .SelectMany(account => ((JsonObject)account.Value!["organizations"]!)
                    .Where(organization => organization.Key.Length > 0)
                    .Select(organization => $"login:{account.Key}:{organization.Key}"))
                .ToList()
            : [];

    // "login:<accountUuid>:<organizationUuid>", read from the Key SignedIn built ("<accountUuid>/<organizationUuid>").
    static Maybe<string> Login(ClaudeAccount account) =>
        account.Key.Split('/') is [{ Length: > 0 } user, { Length: > 0 } organization]
            ? Maybe.From($"login:{user}:{organization}")
            : Maybe<string>.None;

    /// <summary>
    /// The stored account <paramref name="named"/> picks: its number in <paramref name="accounts"/> (from 1, as `list`
    /// shows), its key, or its email when only one stored account has it. Case does not matter.
    /// </summary>
    public static Result<ClaudeAccount> Find(IReadOnlyList<ClaudeAccount> accounts, string named)
    {
        var wanted = named.Trim();
        if (wanted.Length == 0) return Result.Failure<ClaudeAccount>("Name an account: its number, as `claude-account` lists them, or its email.");
        if (int.TryParse(wanted, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            return number >= 1 && number <= accounts.Count
                ? accounts[number - 1]
                : Result.Failure<ClaudeAccount>($"There is no account {number}; {accounts.Count} are stored.");
        var byKey = accounts.Where(a => a.Key.Equals(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byKey.Count == 1) return byKey[0];
        var byEmail = accounts.Where(a => a.Email.Equals(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        return byEmail.Count switch
        {
            1 => byEmail[0],
            0 => Result.Failure<ClaudeAccount>($"No stored account is '{wanted}'. Sign in to it once and Deskbar remembers it."),
            _ => Result.Failure<ClaudeAccount>($"{wanted} is stored in {byEmail.Count} organizations; name it by its number instead."),
        };
    }

    /// <summary>The stored accounts in the order menus and `list` show them: by email, then organization.</summary>
    public static IReadOnlyList<ClaudeAccount> Ordered(IEnumerable<ClaudeAccount> accounts) =>
        accounts.OrderBy(a => a.Email, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.Organization, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>How a menu names an account: "me@example.com (Acme, max)", the parts that are known.</summary>
    public static string Label(ClaudeAccount account)
    {
        var details = new[] { account.Organization, account.Plan }.Where(part => part.Length > 0).ToList();
        return details.Count == 0 ? account.Email : $"{account.Email} ({string.Join(", ", details)})";
    }

    /// <summary>
    /// An account as the pipe reports it: never a token. <paramref name="number"/> is what `use` and `forget` accept.
    /// </summary>
    public static object Describe(ClaudeAccount account, int number, bool current) => new
    {
        number,
        email = account.Email,
        organization = account.Organization,
        plan = account.Plan,
        current,
        signInUntil = account.SignInUntil?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
    };

    /// <summary>The stored form, which the app encrypts before it reaches the disk.</summary>
    public static string Serialize(ClaudeAccount account) => JsonSerializer.Serialize(account);

    /// <summary>A stored account read back; none for text that is not one (a damaged or older file).</summary>
    public static Maybe<ClaudeAccount> Deserialize(string text)
    {
        try
        {
            return JsonSerializer.Deserialize<ClaudeAccount>(text) is { Key.Length: > 0, Credentials.Length: > 0, Profile.Length: > 0 } account
                ? account
                : Maybe<ClaudeAccount>.None;
        }
        catch (JsonException)
        {
            return Maybe<ClaudeAccount>.None;
        }
    }

    // .credentials.json as Claude Code writes it: one line, no indent (measured 2026-12-14), text unescaped.
    static readonly JsonSerializerOptions Compact = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // The file's text with `key` set to the stored object, everything else as it was, written the way Claude Code writes
    // that file: .claude.json indented (ClaudeTrust.Written), .credentials.json on one line (Compact).
    static Result<string> Put(string? json, string key, string value, string file, JsonSerializerOptions written) =>
        ClaudeTrust.Parse(json).ToResult($"{file} is not a JSON object Deskbar can read, so it was left as it is.")
            .Bind(root => ClaudeTrust.Parse(value).ToResult($"The stored account's {key} is damaged; sign in to it again.")
                .Map(stored =>
                {
                    root[key] = stored;
                    return root.ToJsonString(written);
                }));

    static string? Text(JsonObject node, string key) =>
        node[key] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;

    static DateTimeOffset? Milliseconds(JsonObject node, string key) =>
        node[key] is JsonValue value && value.TryGetValue<double>(out var ms) && ms > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)ms)
            : null;
}

/// <summary>
/// One stored Claude sign-in: <see cref="Credentials"/> is Claude Code's "claudeAiOauth" object and <see cref="Profile"/>
/// its "oauthAccount", both as JSON text, kept whole. <see cref="SignInUntil"/> is when the refresh token runs out: past
/// it, switching to the account leaves Claude Code asking for /login again.
/// </summary>
public sealed record ClaudeAccount(
    string Key,
    string Email,
    string Organization,
    string Plan,
    DateTimeOffset? SignInUntil,
    string Credentials,
    string Profile);

/// <summary>The stored accounts in menu order, and the key of the one Claude Code is signed in with now, if any.</summary>
public sealed record ClaudeAccountList(IReadOnlyList<ClaudeAccount> Accounts, string? CurrentKey);

/// <summary>
/// What the tray's "Claude account" submenu and the pipe's `claude-account` act through (ClaudeAccountSwitch in the app,
/// which owns the files and the encryption).
/// </summary>
public interface IClaudeAccounts
{
    /// <summary>Remembers the signed-in account (or refreshes its stored copy), then answers every stored one.</summary>
    Result<ClaudeAccountList> List();

    /// <summary>Signs Claude Code in to the stored account <paramref name="named"/> picks (ClaudeAccounts.Find).</summary>
    Result<ClaudeAccount> Use(string named);

    /// <summary>Drops a stored account. The signed-in one is refused: it would be remembered again at once.</summary>
    Result<ClaudeAccount> Forget(string named);

    /// <summary>
    /// Starts `claude auth login` with no window (Deskbar task 69214298): the browser opens on Claude's sign-in page and
    /// finishes it. For an account not stored yet, or one whose login expired. Fails only when it cannot start.
    /// </summary>
    Result SignInAnother();
}
