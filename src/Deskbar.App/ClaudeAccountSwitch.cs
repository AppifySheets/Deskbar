using System.IO;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Security.Cryptography;
using System.Text;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Tasks;
using Deskbar.Windows.Claude;
using Deskbar.Windows.Control;

namespace Deskbar.App;

// SWITCHING CLAUDE SUBSCRIPTIONS, THE DISK HALF (Deskbar task 6ff7038b). Petre: "give me a simple way to switch between my
// claude subscriptions. what /login would do but with users stored". ClaudeAccounts (Core) decides what Claude Code's two
// files should say; this reads them, keeps the copies and writes them back. The tray's "Claude account" submenu
// (TrayMenu.AddClaudeAccountItems), the bar's background menu and `deskbar.cmd claude-account` all come through here.
//
// REMEMBERING IS AUTOMATIC. Every list (each time the submenu opens) and every switch first copies the signed-in account
// into the store, so any account signed in once, by /login in a session, `claude auth login` or the submenu's "Sign in to
// another account…", is there to switch back to without a browser. The copy is refreshed on each of those, which also
// keeps up with Claude Code rotating the refresh token while that account is in use: the copy taken just before switching
// away is the newest one.
//
// THE STORE is {AppPaths.NewStateDir}\claude-accounts, one file per account, named by a hash of its key (no email in a
// file name) and protected with DPAPI for the current Windows user, as the remote link's secrets are
// (Remote/DpapiSecretStore): the files are refresh tokens, useless copied to another account or PC.
//
// THE WRITE is the one ClaudeTrustFile does: the new text beside the file, then moved over it, so a session reading at that
// moment sees the old file or the new one, never half of one. .credentials.json first, because it is what Claude Code
// signs requests with; .claude.json's profile after it, tried a few times because every running session rewrites that
// file. A session that read .claude.json before the write and saves its copy after it can put the old profile back: that
// only changes the name /status shows, never which account is used, and the next switch or list sets it right.
//
// A RUNNING SESSION AFTER A SWITCH (measured 2026-12-15, Deskbar task 77bcb706): Claude Code notices the new sign-in and,
// at the session's next turn, stops on "This session belongs to another account" unless the move from the account the
// session started as is approved. So every list and every switch approves the moves between the stored accounts
// (ApproveMoves; ClaudeAccounts.MoveKey has the key's shape and the trade-off Petre chose). New sessions start on the new one.
// A stored sign-in past its refresh token's end (SignInUntil, about a month after its last use) switches in and then asks
// for /login, and the new sign-in replaces the stale copy.
public sealed class ClaudeAccountSwitch(string store, Action<string>? trace = null) : IClaudeAccounts
{
    // Claude Code's config folder, as Claude Code itself reads it: CLAUDE_CONFIG_DIR when set (and .claude.json inside
    // it, ClaudeTrustFile.DefaultPath), ~\.claude otherwise.
    static string ConfigFolder =>
        Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } dir
            ? dir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

    static string CredentialsPath => Path.Combine(ConfigFolder, ".credentials.json");

    static string ConfigPath => Deskbar.Hosting.ClaudeTrustFile.DefaultPath;

    // Pulses after each switch this class made (Deskbar task c8971750), from whichever thread the menu or the pipe called
    // Use on. The app hands it to ClaudeSessions.AccountMayHaveChanged, so the bar's usage figures follow the switch at
    // once instead of at the next poll. Switches made elsewhere (/login) are caught by that poll alone.
    readonly Subject<Unit> switched = new();

    /// <summary>A pulse after each switch made here (see the field).</summary>
    public IObservable<Unit> Switched => switched.AsObservable();

    public Result<ClaudeAccountList> List() =>
        Result.Try(() =>
        {
            var current = Remember();
            var stored = ClaudeAccounts.Ordered(Stored());
            // Every list also approves the moves between the stored accounts (Deskbar task 77bcb706), so an account
            // signed in by /login rather than by a switch is covered too, and so is a server, which lists at its start.
            ApproveMoves(stored);
            return new ClaudeAccountList(stored, current.GetValueOrDefault()?.Key);
        }, e => $"Could not read the Claude accounts: {e.Message}");

    public Result<ClaudeAccount> Use(string named) =>
        List().Bind(list => ClaudeAccounts.Find(list.Accounts, named).Bind(account =>
            account.Key == list.CurrentKey
                ? Result.Success(account)
                // A file that cannot be written (held by an antivirus scan, say) is a failure the menu shows, never a throw.
                : Result.Try(() => SignIn(account), e => $"Could not switch to {account.Email}: {e.Message}").Bind(done => done)));

    public Result<ClaudeAccount> Forget(string named) =>
        List().Bind(list => ClaudeAccounts.Find(list.Accounts, named).Bind(account =>
            account.Key == list.CurrentKey
                ? Result.Failure<ClaudeAccount>($"{account.Email} is the account Claude Code uses now; switch to another one first.")
                : Result.Try(() =>
                {
                    File.Delete(FileOf(account));
                    trace?.Invoke($"claude accounts: forgot {account.Key}");
                    return account;
                }, e => $"Could not forget {account.Email}: {e.Message}")));

    // `claude auth login` in a PowerShell window that stays open, so the browser's outcome ("Login successful" or why
    // not) can be read before closing it. Started at the user's request only (the "no launching" rule's exception, as
    // `start` is); claude.exe found the way every Deskbar start finds it (ClaudeLocator). The account it signs in to is
    // remembered at the next list or switch; the one signed in before is already stored by the list that showed the menu.
    public Result SignInAnother() =>
        ClaudeLocator.Find().ToResult(ClaudeLocator.NotFound)
            .Bind(exe => ProgramStarter.Start(new ProgramLaunch("powershell.exe",
                ["-NoExit", "-NoProfile", "-Command", $"& '{exe.Replace("'", "''")}' auth login"],
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))))
            .Bind(_ => Result.Success());

    // The signed-in account, copied into the store; None when Claude Code is not signed in to a subscription here (an
    // API key, logged out, or a sign-in halfway done), which is not an error for a list.
    Maybe<ClaudeAccount> Remember()
    {
        var signed = ClaudeAccounts.SignedIn(ReadOrNull(CredentialsPath), ReadOrNull(ConfigPath));
        if (signed.IsFailure)
        {
            trace?.Invoke($"claude accounts: nothing remembered, {signed.Error}");
            return Maybe<ClaudeAccount>.None;
        }
        Save(signed.Value);
        return signed.Value;
    }

    Result<ClaudeAccount> SignIn(ClaudeAccount account) =>
        ClaudeAccounts.WithCredentials(ReadOrNull(CredentialsPath), account)
            .Tap(text => Replace(CredentialsPath, text))
            // Pulsed once the credentials are in place, which is what Claude Code signs with: a profile write that fails
            // below still leaves the new account signed in, and its usage is what the bar should show.
            .Tap(_ => switched.OnNext(Unit.Default))
            .Bind(_ => WriteProfile(account))
            .Tap(() => trace?.Invoke($"claude accounts: switched to {account.Key}"))
            // After the switch, so the running sessions that started as another stored account carry on as this one
            // instead of stopping on "This session belongs to another account" (ClaudeAccounts.MoveKey has the why).
            .Tap(() => ApproveMoves(ClaudeAccounts.Ordered(Stored())))
            .Map(() => account);

    // .claude.json is rewritten by every running session, so a read that does not parse (one caught halfway) is tried
    // again a moment later, as ClaudeTrustFile.Accept does. A missing file is made: Claude Code reads the profile from it.
    Result WriteProfile(ClaudeAccount account)
    {
        var last = Result.Failure("Not tried.");
        for (var attempt = 0; attempt < 3 && last.IsFailure; attempt++)
        {
            if (attempt > 0) Thread.Sleep(150);
            last = ClaudeAccounts.WithProfile(ReadOrNull(ConfigPath), account).Tap(text => Replace(ConfigPath, text)).Bind(_ => Result.Success());
        }
        return last.IsSuccess ? last : Result.Failure($"Signed in, but the profile in .claude.json was not updated: {last.Error}");
    }

    // Writes "approvedAccountMoves" in .claude.json for every pair of accounts (the stored ones and Claude Code's own
    // knownAccounts, ClaudeAccounts.WithMovesApproved) that lacks one, tried a few
    // times like WriteProfile because running sessions rewrite that file. A failure is traced and never fails the list or
    // the switch it follows: the worst it costs is the picker Claude Code would have shown anyway.
    void ApproveMoves(IReadOnlyList<ClaudeAccount> accounts, IReadOnlyCollection<string>? carried = null)
    {
        var last = Result.Failure("Not tried.");
        for (var attempt = 0; attempt < 3 && last.IsFailure; attempt++)
        {
            if (attempt > 0) Thread.Sleep(150);
            // The read, the change AND the write in one Try: a replace refused while another process holds the file is
            // retried and ends in the trace line, never an exception that would fail the list or the switch.
            last = Result.Try(() => ClaudeAccounts.WithMovesApproved(ReadOrNull(ConfigPath), accounts, carried ?? Carried()).Map(text =>
            {
                text.Tap(changed =>
                {
                    Replace(ConfigPath, changed);
                    trace?.Invoke("claude accounts: approved the moves between the known accounts");
                });
                return text;
            }), e => e.Message).Bind(done => done).Bind(_ => Result.Success());
        }
        if (last.IsFailure) trace?.Invoke($"claude accounts: moves not approved, {last.Error}");
    }

    // A HOSTED START FROM THE PAIRED CLIENT (Deskbar task db1f200c). The client's half: every login it knows (its
    // knownAccounts and its stored accounts, uuids only), sent with each start (HostedStarts.Send, StartHosted.Logins). Read
    // on the pool by the caller. A failure gives none and is traced: the start still goes, as it did before this.
    // The kept carried logins go too, after this PC's own (Deskbar task ca4f20b4): on the client they are the servers'
    // (HostedRows.Logins), so a session started on one server and moved on to another is approved there for the first
    // one's account. On a server the same list goes back to its client with every set of rows (RemoteHosting).
    public IReadOnlyList<string> Logins() =>
        Result.Try(() => ClaudeAccounts.Logins(ReadOrNull(ConfigPath), Stored().ToList(), Carried()), e => e.Message)
            .TapError(error => trace?.Invoke($"claude accounts: logins not read for a hosted start, {error}"))
            .GetValueOrDefault([]);

    // The server's half: before a hosted session runs (RemoteHosting.Run), the moves between the client's logins, this PC's
    // knownAccounts and its stored accounts are approved, so a session started as the client's account carries on as the
    // one signed in here. Called on the pool; never throws, a failure is only traced (the picker is the worst it costs).
    // ON THE CLIENT the same call keeps and approves the logins a server reports with its rows (HostedRows.Logins, Deskbar
    // task ca4f20b4, HostedStarts.Rows), and runs with none right before a moved session resumes here (SessionMover.ToHere):
    // a session started on a server belongs to the server's account, and this PC may never have signed in to it.
    public void ApproveCarried(IReadOnlyCollection<string> logins) =>
        Result.Try(() => ClaudeAccounts.Ordered(Stored()), e => e.Message)
            .Tap(stored => ApproveMoves(stored, KeepCarried(logins)))
            .TapError(error => trace?.Invoke($"claude accounts: carried moves not approved, {error}"));

    // THE CARRIED LOGINS ARE KEPT (review of Deskbar task db1f200c, finding 2). Every running Claude session rewrites
    // .claude.json, and one that read it before the approval and saves after it puts the old copy back (ClaudeTrustFile has
    // the same race for trust). The session only finds out at its next turn, too late for a retry here. So the logins a
    // client carried are kept beside the stored accounts, newest first and at most ClaudeAccounts.CarriedLimit, and every
    // list (one at start) and every switch on this PC approves them again with the rest (ApproveMoves with no carried).
    // Uuids only, as they came off the link; nothing secret.
    string CarriedPath => Path.Combine(store, "carried-logins.txt");
    readonly object carriedGate = new();

    IReadOnlyList<string> Carried()
    {
        lock (carriedGate)
            return Result.Try(() => File.Exists(CarriedPath) ? ClaudeAccounts.CarriedLogins(File.ReadAllLines(CarriedPath)) : [],
                    e => e.Message)
                .TapError(error => trace?.Invoke($"claude accounts: carried logins not read, {error}"))
                .GetValueOrDefault([]);
    }

    // The new logins first, then the kept ones, capped; written back when that changed anything. Answers what to approve.
    IReadOnlyList<string> KeepCarried(IReadOnlyCollection<string> logins)
    {
        lock (carriedGate)
        {
            var kept = Carried();
            var merged = ClaudeAccounts.CarriedLogins(logins.Concat(kept));
            if (!merged.SequenceEqual(kept))
                Result.Try(() =>
                    {
                        Directory.CreateDirectory(store);
                        var temp = $"{CarriedPath}.{Guid.NewGuid():N}.tmp";
                        File.WriteAllLines(temp, merged);
                        File.Move(temp, CarriedPath, overwrite: true);
                    }, e => e.Message)
                    .TapError(error => trace?.Invoke($"claude accounts: carried logins not kept, {error}"));
            return merged;
        }
    }

    IEnumerable<ClaudeAccount> Stored() =>
        Directory.Exists(store)
            ? Directory.EnumerateFiles(store, "*.bin").Select(Load).Where(found => found.HasValue).Select(found => found.Value).ToList()
            : [];

    // A file that will not unprotect (another Windows user's, or damaged) or parse is skipped, not an error: the account
    // is simply not offered until it is signed in to again.
    static Maybe<ClaudeAccount> Load(string file)
    {
        try
        {
            return ClaudeAccounts.Deserialize(Encoding.UTF8.GetString(
                ProtectedData.Unprotect(File.ReadAllBytes(file), null, DataProtectionScope.CurrentUser)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return Maybe<ClaudeAccount>.None;
        }
    }

    void Save(ClaudeAccount account)
    {
        Directory.CreateDirectory(store);
        var target = FileOf(account);
        // A temp name of its own per write: the list at start (App) and one from the menu or the pipe can save the same
        // account at the same moment, and a shared name made one of them fail.
        var temp = $"{target}.{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(temp, ProtectedData.Protect(Encoding.UTF8.GetBytes(ClaudeAccounts.Serialize(account)), null, DataProtectionScope.CurrentUser));
        File.Move(temp, target, overwrite: true);
    }

    // A hash of the key, so the folder's listing names no email and no organization.
    string FileOf(ClaudeAccount account) =>
        Path.Combine(store, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account.Key)))[..16].ToLowerInvariant() + ".bin");

    static string? ReadOrNull(string path) => File.Exists(path) ? File.ReadAllText(path) : null;

    // The new text beside the file, then moved over it in one step (ClaudeTrustFile.Replace's reason).
    static void Replace(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var beside = $"{path}.deskbar-{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(beside, text);
            File.Move(beside, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(beside)) File.Delete(beside);
        }
    }
}
