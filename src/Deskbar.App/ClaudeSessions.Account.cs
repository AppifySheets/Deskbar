using System.IO;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE USAGE METER FOLLOWS THE CLAUDE ACCOUNT (Deskbar task c8971750). Petre: "when i change the active claude account,
// usage should immediately update". The meter (ReadUsageIfDue, UsageMeter.Due) reads on its own schedule: every minute
// while a session runs, every 3 minutes while work waits, and not at all while nothing runs. So after a switch the bar kept
// the OLD account's figures for up to a minute, or until something ran, and Merge even kept a window the new account's
// first reading did not name.
//
// WHAT COUNTS AS A SWITCH. Any change of the account Claude Code is signed in to, whoever made it:
//   * the tray's or the bar's "Claude account" submenu and `deskbar.cmd claude-account use` (ClaudeAccountSwitch), which
//     nudge AccountMayHaveChanged at once through ClaudeAccountSwitch.Switched, so the reading starts within a moment;
//   * /login in a session or `claude auth login` (the submenu's "Sign in to another account…" among them), which nothing
//     tells Deskbar about: every poll (Poll, 15 seconds) looks at the write times of .credentials.json and .claude.json,
//     and reads the credentials only when one moved. .claude.json is in the stamp for a Claude Code whose credentials
//     do not name their account, where the key comes from the profile, which /login can write after the credentials.
//     Claude Code also rewrites the files when it rotates its tokens or saves its settings; the account they name is
//     then the same, so nothing happens;
//   * a /login made while Deskbar was closed: the account the kept usage belongs to is in state.json
//     (AppState.UsageAccount), and the first look after a start compares with it.
// The poll runs only while Claude tasks are on (ClaudeTasksInEffect), as the meter itself does; with them off a switch
// is not looked at, and the forced look from Deskbar's own switch sends no probe either.
// The account is told apart by ClaudeAccounts.KeyOf (accountUuid/organizationUuid), never by email: one email can be
// signed in to a personal plan and to a Team organization, each with its own limits.
//
// WHAT A SWITCH DOES:
//   * the reading kept and the reckoning's memory go (WorkspaceManager.ForgetUsage), and so does the reckoning held here
//     (its readings, this window's rate and the estimate): they were the old account's. Its rate is filed under it, and the
//     new account starts from the rate filed when it was last left (AppState.UsageAccountRates). The usage line is empty for the
//     few seconds the probe takes, which is better than the old account's numbers under the new one's name;
//   * a reading is owed (owedReading) and ReadUsageIfDue sends it ahead of the schedule, whether or not anything runs.
//     The probe opens a five-hour window on the new account if none is open, the cost UsageMeter's header weighs for
//     quiet moments; here Petre has just asked for the figure by switching, so it is paid;
//   * a probe already running was sent under the old sign-in, or straddles the switch: its answer is dropped (the
//     generation it was sent in no longer matches, see accountGeneration) and the owed reading goes right after it.
//   * every session's prompt cache counts as cold from the switch on (task f6fc30fc, CacheSince): a cache belongs to one
//     account. Keep-warm drops its plans and judges again at once, leaving out every session whose last call came before
//     the switch; a wake of a big one is compacted first (ResumeCompaction.VerdictOf); the reload estimate prices it cold.
//   * the tasks the usage reserve stopped under the old account carry on without waiting for the pace's slots (Deskbar task
//     7e9980b9, NoteStoppedByOldAccount in ClaudeSessions.ReserveStop.cs).
// The probe's answer still counts as proof that the usage limit is gone when a session waits for one (limitWait in
// ReadUsageIfDue): switching to an account with room is exactly what lifts a limit stop.
//
// The first look after Deskbar starts is a switch only when state.json names another account; otherwise it records the
// account, and "Deskbar started" reads anyway.
public sealed partial class ClaudeSessions
{
    // The account signed in at the last look, none before the first look or while signed in to none.
    Maybe<string> accountKey = Maybe<string>.None;

    // Whether the first look happened: a change is only a switch once something was seen before it.
    bool accountLooked;

    // .credentials.json's and .claude.json's write times and lengths at the last look, so a poll reads only after a change.
    ((DateTime, long) Credentials, (DateTime, long) Config) credentialsStamp;

    // Bumped on each switch. A probe remembers the generation it was sent in, and an answer from an earlier one is dropped.
    int accountGeneration;

    // A reading ReadUsageIfDue owes ahead of the schedule, with its reason for the trace and `deskbar usage`.
    Maybe<string> owedReading = Maybe<string>.None;

    string CredentialsPath => Path.Combine(claudeHome, ".credentials.json");

    static string ConfigPath => Deskbar.Hosting.ClaudeTrustFile.DefaultPath;

    /// <summary>
    /// When the signed-in Claude account last changed, as Deskbar saw it (AppState.UsageAccountSince), or null when no
    /// switch was seen: every call before it wrote a cache the account now signed in cannot read, so each warmth rule counts
    /// it cold (ResumeCompaction.Warm, task f6fc30fc). Read on the UI thread; a step that runs off it takes the value first.
    /// </summary>
    public DateTimeOffset? CacheSince => manager.State.UsageAccountSince;

    /// <summary>
    /// Looks whether the Claude account changed and, when it did, drops the old account's usage and reads the meter at
    /// once. Called by every poll and, right after a switch from Deskbar's own menu or pipe, by the app
    /// (ClaudeAccountSwitch.Switched). <paramref name="force"/> reads the credentials even when their write time did not
    /// move (a switch whose two writes land within the file system's time resolution). On the scheduler (UI thread).
    /// </summary>
    public void AccountMayHaveChanged(bool force = false)
    {
        // With Claude tasks off the meter is off too (the poll never runs), so the menu's nudge reads nothing either.
        if (!manager.State.ClaudeTasksInEffect) return;
        var stamp = (StampOf(CredentialsPath), StampOf(ConfigPath));
        if (accountLooked && !force && stamp == credentialsStamp) return;
        credentialsStamp = stamp;
        var key = ReadAccountKey();
        if (!accountLooked)
        {
            accountLooked = true;
            accountKey = key;
            if (key.HasNoValue) return;
            // A switch while Deskbar was closed: the account recorded (AppState.UsageAccount) is another. Whether a usage
            // reading is kept does not matter (review of task f6fc30fc): the old account's prompt caches end here either
            // way. The switch is timed by the credentials' write, not by this start (SwitchMomentOf).
            if (SwitchedFromRecorded(key.Value))
            {
                AccountSwitched(key.Value, SwitchMomentOf(stamp.Item1));
                return;
            }
            manager.NoteUsageAccount(key.Value);
            return;
        }
        // Signed out, or halfway through a /login (the two files name different accounts): wait for the sign-in to
        // settle rather than count a switch to "nobody" and another back.
        if (key.HasNoValue || key == accountKey) return;
        var hadOne = accountKey.HasValue;
        accountKey = key;
        // The first account seen after starting signed out is no switch away from anything: the meter's own schedule reads
        // it, as it did before this task.
        // Review of task f6fc30fc: unless it is not the account recorded last (a start signed out, or halfway through a
        // /login, then a sign-in to another account), whose sessions' caches this one cannot read.
        if (!hadOne)
        {
            if (SwitchedFromRecorded(key.Value)) AccountSwitched(key.Value, SwitchMomentOf(stamp.Item1));
            else manager.NoteUsageAccount(key.Value);
            return;
        }
        AccountSwitched(key.Value);
    }

    // The reckoning held here goes whole, the rate the window before taught included: a Max plan's points cost a
    // different share of dollars than a Pro plan's, so the new account never borrows the old one's rate. It starts from the
    // rate it taught when it was last signed in, and from UsageReckoning.Start only the first time (task d93834c0: on 2026-12-30 the
    // default, $1.18, priced a session at 11.3 points an hour instead of 3, and the pace stayed at 1 for 37 minutes).
    // `seenAt`: when the switch happened, if better known than now (SwitchMomentOf); now otherwise, which a poll sees within
    // its 15 seconds.
    void AccountSwitched(string account, DateTimeOffset? seenAt = null)
    {
        accountGeneration++;
        var at = seenAt ?? scheduler.Now;
        // The old account's rate: this window's, else what state.json would hand on (a switch made while Deskbar was closed
        // comes before the first sum, so nothing is learned in memory yet), else the window before's.
        manager.ForgetUsage(account, at, rateOfWindow
            .Or(() => manager.State.ReckoningMemory?.Carried is { } carried ? Maybe.From(carried) : Maybe<ReckoningRate>.None)
            .Or(rateBefore));
        NoteStoppedByOldAccount();
        // The kept plans were judged under the old account (task f6fc30fc): none goes, and the next poll's scan judges every
        // candidate again with CacheSince, which leaves out each one last called before the switch.
        keepWarmPlans = [];
        lastKeepWarmScan = DateTimeOffset.MinValue;
        previousReadings = previousReadings.Clear();
        untraced = untraced.Clear();
        rateOfWindow = Maybe<ReckoningRate>.None;
        // No readings, and the new account's own rate as the window before's, if it taught one (ForgetUsage left it there).
        RestoreReckoning();
        lastReckoned = Maybe<DateTimeOffset>.None;
        Estimate = null;
        owedReading = "the Claude account changed";
        trace?.Invoke("claude sessions: the Claude account changed; the old account's usage reading is dropped, the meter reads now, "
            + "and every session's prompt cache counts as cold from now");
        ReadUsageIfDue(scheduler.Now, manager.State.ClaudeResumeInEffect);
    }

    // Whether the signed-in account is not the one state.json recorded last. None recorded (an older state.json) is no
    // switch: the first look only records it, as before.
    bool SwitchedFromRecorded(string account) => manager.State.UsageAccount is { } kept && kept != account;

    // WHEN A SWITCH DESKBAR DID NOT WATCH HAPPENED (review of task f6fc30fc): one made while Deskbar was closed, or while it
    // saw no account. The sign-in wrote .credentials.json, so its last write is no earlier than the switch; Claude Code may
    // have rewritten it since (a token refresh), which only moves the moment later, and a later moment errs on the safe
    // side (more calls counted cold, none of the old account's counted warm). Never later than now, and now when the file
    // has no write time (a Claude Code that keeps its credentials elsewhere).
    DateTimeOffset SwitchMomentOf((DateTime WrittenUtc, long Length) credentials) =>
        credentials.WrittenUtc == default
            ? scheduler.Now
            : new DateTimeOffset(DateTime.SpecifyKind(credentials.WrittenUtc, DateTimeKind.Utc)) is var written && written < scheduler.Now
                ? written
                : scheduler.Now;

    // Both files are read off nothing but the disk, and any failure (a file mid-write, no access) is "not known now",
    // which AccountMayHaveChanged waits out: the next stamp change, or the next poll after a forced look, tries again.
    Maybe<string> ReadAccountKey()
    {
        try
        {
            return ClaudeAccounts.KeyOf(ReadOrNull(CredentialsPath), () => ReadOrNull(ConfigPath));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The stamp is forgotten so the next poll reads again instead of waiting for another write.
            credentialsStamp = default;
            return accountKey;
        }
    }

    // Shares delete, so this poll never blocks a replace of either file (Deskbar.Hosting.ClaudeFiles, task 876c2b47).
    static string? ReadOrNull(string path) => Deskbar.Hosting.ClaudeFiles.Read(path);

    static (DateTime, long) StampOf(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.LastWriteTimeUtc, info.Length) : default;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return default;
        }
    }
}
